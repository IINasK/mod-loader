using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed partial class P2PService {
    Timer cleanupRetry;
    int cleaning;
    // Completion is durable before removing bytes. The small signed status channel
    // remains available independently, so an offline friend does not retain a ZIP.
    internal void CleanupCompletedTransfers() {
        foreach(var session in SnapshotSessions())TryCleanupCompletedTransfer(session);
    }

    void TryCleanupCompletedTransfer(P2PSession session) {
        lock(session)lock(startGate) {
            // A confirmed discard is durable even when Windows has the partial
            // download open. Retry releasing its transport, never its installation.
            bool discard=session.Discarded&&!session.Completed;
            if(disposed||session.Mode!="installed-zip"||(!session.Completed&&!discard)||session.Stage!=null||
                session.NextCleanupUtc>DateTime.UtcNow)return;
            bool clearDifferences=(discard||session.HistoryDismissed)&&!session.Sender&&session.CompareBeforePack;
            if(!discard&&!session.Sender&&session.ModsOnly&&session.Phase!="installed")return;
            if(!discard&&session.Sender&&session.Lifecycle&&
                (session.Recipients.Length==0||session.Recipients.Any(peer=>!Terminal(peer.Phase))))return;
            bool ready=session.Sender||installedCatalog!=null&&installedData!=null&&session.ReceiptId!=null;
            if(!discard&&!ready&&!clearDifferences)return;
            bool mayRelease=discard||session.Lifecycle||session.Sender||session.TransportReleased;
            FileStream offlineLease=null;
            try {
                bool transport=(discard||ready)&&mayRelease&&(NeedsPayloadCleanup(Folder(session),session.TransportReleased)||discard&&!session.TransportReleased);
                bool installation=ready&&!session.Sender&&!session.InstallArtifactsCleaned&&
                    (!discard||session.ReceiptId==session.TransactionId);
                if(!transport&&!installation&&!session.CleanupPending&&(!clearDifferences||!File.Exists(SyncDifferencesPath(session))))return;
                // The private report is outside Syncthing. A second window can
                // dismiss it without owning the transport's exclusive lease.
                if(clearDifferences&&!transport)ForgetSyncDifferences(session);
                if(!Engine.Running&&(transport||installation)) {
                    string home=Safe.In(Root,"syncthing");Safe.NoLinks(home);Directory.CreateDirectory(home);
                    // The same lease is held by the helper owner for its entire life.
                    // Never remove a shared folder while another app instance owns it.
                    string lease=Safe.In(home,"engine.lock");Safe.NoLinks(lease);
                    try{offlineLease=new FileStream(lease,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
                    catch(IOException){if(discard)throw;return;}
                }
                InstalledSnapshotInstaller installer=null;
                if(installation) {
                    installer=new InstalledSnapshotInstaller(session.Destination,installedData,installedCatalog,installedFixture);
                    installer.ReadManifest(session.ReceiptId); // authenticated, committed installation proof
                }
                if(transport) {
                    ValidateCleanupTarget(session);
                    if(Engine.Running)CleanupTransport(session,false);
                    else {
                        ReleaseInstalledPayload(Folder(session));
                        if(!session.AwaitingCancelReceipt)CloseHostDecision(session);
                    }
                    session.TransportReleased=true;
                }
                if(clearDifferences&&transport)ForgetSyncDifferences(session);
                if(installation) {
                    if(!installer.CleanupCompletedArtifacts(session.ReceiptId))
                        throw new IOException("A instalação ainda não tem um recibo concluído para liberar seus temporários.");
                    session.InstallArtifactsCleaned=true;
                }
                bool changed=session.CleanupPending||session.CleanupError!=null||installation||transport;
                session.CleanupPending=false;session.CleanupError=null;
                if(changed)Save();
            } catch(Exception ex) {
                if(!(ex is IOException)&&!(ex is UnauthorizedAccessException)&&!(ex is System.Net.WebException))throw;
                string kind=ex.GetType().Name;
                bool changed=!session.CleanupPending||session.CleanupError!=kind;
                session.CleanupPending=true;session.CleanupError=kind;
                session.NextCleanupUtc=DateTime.UtcNow.AddSeconds(5);
                ScheduleCleanupRetry();
                if(changed) {
                    OnlineDiagnostics.Record("p2p.cleanup.pending",null,"Limpeza local pendente; uma nova tentativa será feita.",
                        new{Id=DiagnosticId(session.Id),ErrorType=kind});
                    try{Save();}catch(IOException){}catch(UnauthorizedAccessException){}
                }
            } finally {if(offlineLease!=null)offlineLease.Dispose();}
        }
    }
    static bool PayloadName(string path){
        return Regex.IsMatch(Path.GetFileName(path),
            @"\A(?:\.stignore|pack\.zip\.part|(?:\.syncthing\.|~syncthing~)(?:pack\.zip|ready\.json|sync-preview\.json)\.tmp|pack\.zip|ready\.json|sync-preview\.json)\z",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    }
    static bool NeedsPayloadCleanup(string folder,bool released){
        if(!Directory.Exists(folder))return false;
        if(!released)return true;
        Safe.NoLinks(folder);
        // Syncthing can release its last handle after the ZIP has gone.
        // Revisit empty transports and marker-only folders without touching user files.
        bool empty=true;
        foreach(var entry in Directory.EnumerateFileSystemEntries(folder)){
            empty=false;
            if(PayloadName(entry)&&File.Exists(entry))return true;
            if(Path.GetFileName(entry)==".stfolder"&&Directory.Exists(entry)){
                Safe.NoLinks(entry);
                if(!Directory.EnumerateFileSystemEntries(entry).Any())return true;
            }
        }
        return empty;
    }
    // The transport lives in Documents. A user may put other files here.
    static void ReleaseInstalledPayload(string folder){
        Safe.NoLinks(folder);
        if(!Directory.Exists(folder))return;
        foreach(string path in Directory.GetFiles(folder).Where(PayloadName)){
            Safe.NoLinks(path);File.Delete(path);
        }
        string marker=Safe.In(folder,".stfolder");
        Safe.NoLinks(marker);
        if(Directory.Exists(marker)){
            foreach(string path in Directory.GetFiles(marker).Where(p=>Regex.IsMatch(Path.GetFileName(p),@"\Asyncthing-folder-[a-f0-9]{6}\.txt\z"))){
                Safe.NoLinks(path);File.Delete(path);
            }
            if(!Directory.EnumerateFileSystemEntries(marker).Any())Directory.Delete(marker);
        }
        if(!Directory.EnumerateFileSystemEntries(folder).Any())Directory.Delete(folder);
    }
    void ValidateCleanupTarget(P2PSession session) {
        string folder=Path.GetFullPath(Folder(session)).TrimEnd('\\');
        Func<string,string,bool> contains=(parent,path)=>String.Equals(parent,path,StringComparison.OrdinalIgnoreCase)||
            path.StartsWith(parent+"\\",StringComparison.OrdinalIgnoreCase);
        if(contains(folder,Root.TrimEnd('\\'))||!String.IsNullOrEmpty(session.Destination)&&
            (contains(folder,Path.GetFullPath(session.Destination).TrimEnd('\\'))||contains(Path.GetFullPath(session.Destination).TrimEnd('\\'),folder)))
            throw new IOException("A pasta temporária se sobrepõe aos dados privados ou à instalação. A limpeza foi preservada para revisão.");
        Safe.NoLinks(folder);
    }
    void ScheduleCleanupRetry() {
        if(cleanupRetry!=null||disposed)return;
        cleanupRetry=new Timer(_=>{
            if(disposed||Interlocked.Exchange(ref cleaning,1)!=0)return;
            try {
                CleanupCompletedTransfers();
                lock(startGate)if(!SnapshotSessions().Any(session=>session.CleanupPending)) {
                    var timer=Interlocked.Exchange(ref cleanupRetry,null);if(timer!=null)timer.Dispose();
                }
            } catch(Exception ex) {
                if(ex is OutOfMemoryException)throw;
                OnlineDiagnostics.Record("p2p.cleanup.retry.failed",null,"A limpeza será tentada novamente.",new{ErrorType=ex.GetType().Name});
            } finally {Interlocked.Exchange(ref cleaning,0);}
        },null,5000,5000);
        if(disposed){var timer=Interlocked.Exchange(ref cleanupRetry,null);if(timer!=null)timer.Dispose();}
    }
}
