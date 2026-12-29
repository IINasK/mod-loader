using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

internal sealed class P2PReceiveOptions {
    public bool Exact, UpdateKnown, BackupUpdates, ReplaceConflicts, UseHostVersions;
    public bool OnlyMissing, NeedsReview;
    public string[] UserFolders = new string[0];

    void RequireReplacementConsent(){
        if(!OnlyMissing)return;
        NeedsReview=true;
        throw new IOException(GeneralStyle.T("Há arquivos novos no destino. Nada foi substituído. Clique em Retomar para revisar.",
            "New files appeared at the destination. Nothing was replaced. Click Resume to review."));
    }
    internal bool? UpdateBackup() {
        RequireReplacementConsent();
        return UseHostVersions || Exact || UpdateKnown ? (bool?)BackupUpdates : null;
    }
    internal bool Replace(ModVersionDifference difference) {
        RequireReplacementConsent();
        if ((UseHostVersions || Exact || ReplaceConflicts) && difference.CanReplace) return true;
        if (UseHostVersions || Exact) throw new IOException(difference.Name + ": " + difference.Detail);
        difference.SkipSelected = difference.AllowSkip;
        return false;
    }
    internal bool AllowsFolders(string[] requested) {
        return UserFolders != null && requested.All(path => UserFolders.Contains(path, StringComparer.OrdinalIgnoreCase));
    }
}

internal sealed class P2PSession {
    public bool? SendVerifiedOnly;
    public bool ModsOnly, AutoSyncOnClean;
    public P2PReceiveOptions ReceiveOptions;
    public string Id, Name, Hash, Peer, Mode, Destination, ReceiptId, Error, Stage, RelayDevice;
    public bool Lifecycle, Held, ReceiptClosed, ExportAllPresets, CompareBeforePack;
    public volatile bool Discarded;
    internal bool AwaitingCancelReceipt {get{return Sender&&Discarded&&CompareBeforePack&&Recipients.Any(peer=>!peer.ReceiptClosed);}}
    [System.Web.Script.Serialization.ScriptIgnore] internal volatile bool HostStopped;
    [System.Web.Script.Serialization.ScriptIgnore] internal string DecisionDevice;
    public string Phase, TransactionId, ProjectError, ExportPreset;
    public string CreatedUtc, ConnectedUtc, DisconnectedUtc;
    [System.Web.Script.Serialization.ScriptIgnore] public string LastPublishedNoticePhase;
    [System.Web.Script.Serialization.ScriptIgnore] public DateTime NextProgressNoticeUtc;
    [System.Web.Script.Serialization.ScriptIgnore] public System.Diagnostics.Stopwatch DownloadWatch;
    [System.Web.Script.Serialization.ScriptIgnore] public bool ConnectionObserved;
    [System.Web.Script.Serialization.ScriptIgnore] public DateTime NextChoiceScanUtc;
    [System.Web.Script.Serialization.ScriptIgnore] public volatile GeneralModState OfferSource;
    public string OfferFingerprint;
    public int? ModsOutsidePack;
    public string[] ReceivedGeneratedConfigs;
    public List<OwnedChange> SyncCleanup;
    public int SyncLocalExtrasKept, SyncHostFilesDifferent;
    internal bool HasSyncDifferences {get{return SyncLocalExtrasKept>0||SyncHostFilesDifferent>0;}}
    internal bool PartialSync {get{return ModsOnly&&(ReceiverSkippedCount>0||SkippedModNames!=null&&SkippedModNames.Length>0);}}
    [System.Web.Script.Serialization.ScriptIgnore] public volatile P2PInstallProgress InstallProgress;
    [System.Web.Script.Serialization.ScriptIgnore] public volatile P2PSyncProgress SyncProgress;
    [System.Web.Script.Serialization.ScriptIgnore] public volatile int SyncMode;
    public P2PRecipient[] Recipients=new P2PRecipient[0];
    [System.Web.Script.Serialization.ScriptIgnore] public bool RecoveryPending;
    public long Size;
    public bool Deferred, Automatic;
    public long PreparationBytes,PreparationTotal;
    public string PayloadHash;
    public string[] SelectedMods, SkippedVerificationMods;
    public string[] SkippedModNames;
    public int ReceiverSkippedCount;
    public P2POutputSelection[] GeneratedConfigSelection;
    [System.Web.Script.Serialization.ScriptIgnore] public volatile P2PVerificationIssue VerificationIssue;
    [System.Web.Script.Serialization.ScriptIgnore] public GeneralModList ReviewedProject;
    [System.Web.Script.Serialization.ScriptIgnore] public int ChoiceNotified;
    [System.Web.Script.Serialization.ScriptIgnore] public volatile bool NexusReviewing;
    public bool Sender, Paused, AutoInstall, Completed, ListImported, HistoryDismissed;
    public bool TransportReleased, InstallArtifactsCleaned, CleanupPending;
    public bool SyncBackupAvailable, SyncBackupRestored;
    internal bool AwaitingProjectSave {get{return !Sender&&Completed&&ModsOnly&&!ListImported;}}
    public string CleanupError;
    [System.Web.Script.Serialization.ScriptIgnore] public DateTime NextCleanupUtc;
    public override string ToString(){return GeneralStyle.T(Sender?"Enviando · ":"Recebendo · ",Sender?"Sending · ":"Receiving · ")+Name;}
}
internal sealed class P2PTransferStatus {
    internal int Percent;
    internal string HostDecision;
    internal P2PSyncProgress HostScan;
    internal bool Connected,RemotePaused,Accepted,Unavailable,PackIndexed;
    internal P2PRecipientProgress[] Recipients=new P2PRecipientProgress[0];
}
internal sealed partial class P2PService : IDisposable {
    internal readonly string Root, Store;
    internal static string TransferStore {get{return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),GeneralAppPaths.ProductName,"Pacotes P2P");}}
    internal readonly SyncthingEngine Engine;
    internal readonly List<P2PSession> Sessions;
    readonly string statePath;
    readonly object startGate=new object();
    Timer pump;
    int pumping;
    volatile bool disposed;
    P2PSession[] receivers=new P2PSession[0];
    P2PSession[] installedSessions=new P2PSession[0];
    FixedCatalog installedCatalog;
    string installedData;
    bool installedFixture;
    internal event Action<P2PSession> SnapshotInstalled;
    internal Func<P2PSession,bool> RegisterProject;
    internal Func<string[],bool> ApproveUserFolders;
    internal Func<ModVersionDifference,bool> ChooseVersion;
    internal Func<int,bool?> ChooseUpdates;
    internal Func<P2PSession,Task<bool>> ConfirmConnection;
    internal Action<GeneralModList> ReviewReceived;
    internal Action<bool> Notice;
    internal void Notify(bool completed=false){
        var notice=Notice;
        if(notice!=null)try{notice(completed);}catch(Exception ex){OnlineDiagnostics.Record("p2p.sound",null,ex.GetType().Name);}
    }
    internal void NotifyChoice(P2PSession session){
        if(Interlocked.Exchange(ref session.ChoiceNotified,1)==0)Notify();
    }
    internal string ApplicationData {get{return installedData;}}
    internal void MarkSyncBackupRestored(string receiptId){
        var matches=SnapshotSessions().Where(session=>session.ReceiptId==receiptId&&session.SyncBackupAvailable).ToArray();
        foreach(var session in matches){session.SyncBackupAvailable=false;session.SyncBackupRestored=true;}
        if(matches.Length>0)Save();
    }
    internal void SaveGeneratedConfigChoice(){Save();}
    internal bool Installing {get{return installedSessions.Any(s=>s.Stage!=null&&!s.Completed&&String.IsNullOrEmpty(s.Error));}}
    internal bool HasActiveTransfers {get{
        return Installing||SnapshotSessions().Any(session=>!session.Completed&&!session.Discarded&&
            !session.Paused&&!session.Held&&!session.RecoveryPending&&String.IsNullOrEmpty(session.Error)&&
            (!session.Sender||session.Peer!=null||session.Recipients.Any(recipient=>!Terminal(recipient.Phase))));
    }}
    readonly object manifestsLock=new object();
    readonly Dictionary<string,P2PManifest> allowedManifests=new Dictionary<string,P2PManifest>();
    internal P2PService(string root,string store,bool localOnly=false,bool offerRecovery=false){
        Root=Path.GetFullPath(root);Store=Path.GetFullPath(store);Safe.NoLinks(Root);Safe.NoLinks(Store);
        if(Root.TrimEnd('\\').Equals(Store.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase))throw new IOException("Separe os arquivos privados da pasta de transferência.");
        statePath=Safe.In(Root,"sessions.json");Engine=new SyncthingEngine(Safe.In(Root,"syncthing"),localOnly);
        if(!localOnly){
            Notice=GeneralAttention.Play;
            ReviewReceived=list=>GeneralNexusInfo.ReviewReceivedList(list);
        }
        if(File.Exists(statePath)){
            // WriteJson uses UTF-8 and the same serializer. Never reject a
            // successfully written index solely because of its encoded size.
            if(new FileInfo(statePath).Length>3L*Safe.Json.MaxJsonLength)throw new IOException("Registro de compartilhamentos inválido.");
            Sessions=Safe.Json.Deserialize<List<P2PSession>>(File.ReadAllText(statePath));
        }else Sessions=new List<P2PSession>();
        if(Sessions==null||Sessions.Count>100)throw new IOException("Registro de compartilhamentos inválido.");
        var ids=new HashSet<string>();
        foreach(var session in Sessions){
            // Older receivers persisted the rejected selection before sending a choice.
            // Recover only that pre-install state. Never infer permission to remove files.
            if(session!=null&&!session.Sender&&session.CompareBeforePack&&!session.Completed&&!session.Discarded&&
                session.PayloadHash==null&&session.TransactionId==null&&session.ReceiptId==null&&session.Phase==null&&
                session.SyncCleanup!=null&&session.SyncCleanup.Count>FixedInstaller.ExtraResetLimit){
                session.SyncCleanup=null;
                session.ReceiveOptions=null;
                session.AutoSyncOnClean=false;
                session.Error=CleanupLimitMessage();
            }
            Validate(session);
            session.Stage=null;
            if(!ids.Add(session.Id))throw new IOException("Compartilhamento repetido.");
            if(offerRecovery&&!session.Sender&&!session.Completed&&!session.Discarded&&session.Mode=="installed-zip"){
                string folder=Folder(session);
                session.RecoveryPending=!session.Held&&(session.TransactionId!=null||session.Phase!=null||
                    (Directory.Exists(folder)&&Directory.EnumerateFiles(folder).Any(path=>Path.GetFileName(path).IndexOf("pack.zip",StringComparison.OrdinalIgnoreCase)>=0)));
            }
        }
        RefreshSessions();
        CleanupCompletedTransfers();
    }
    static void Validate(P2PSession s){
        if(s==null||!Regex.IsMatch(s.Id??"","\\Aml-[a-f0-9]{32}\\z")||!P2PPack.HashValid(s.Hash)||String.IsNullOrWhiteSpace(s.Name)||s.Name.Length>300||s.Name.Any(Char.IsControl)||(s.Peer!=null&&!P2PInvite.DeviceValid(s.Peer)))throw new IOException("Registro de compartilhamento inválido.");
        if(s.RelayDevice!=null&&(s.Sender||!P2PInvite.DeviceValid(s.RelayDevice)))throw new IOException("Identidade de relay inválida na sessão.");
        if(s.Recipients==null||s.Recipients.Length>3||s.Recipients.Any(p=>p==null||!P2PInvite.DeviceValid(p.Device))||s.Recipients.Select(p=>p.Device).Distinct().Count()!=s.Recipients.Length)
            throw new IOException("Destinatários inválidos.");
        if(s.ExportPreset!=null&&!Regex.IsMatch(s.ExportPreset,@"\A[A-Za-z0-9_-]{1,120}\z"))throw new IOException("Preset de compartilhamento inválido.");
        if(s.TransactionId!=null&&!Regex.IsMatch(s.TransactionId,@"\A[a-f0-9]{32}\z"))
            throw new IOException("Transação inválida.");
        if(s.CompareBeforePack&&(!s.Lifecycle||!s.Automatic||s.Recipients.Length>1))throw new IOException("Registro de comparação inválido.");
        if(s.SyncCleanup!=null&&(s.Sender||!s.CompareBeforePack||s.SyncCleanup.Count>FixedInstaller.ExtraResetLimit||
            s.SyncCleanup.Any(file=>file==null||!FixedInstaller.SyncCleanupEntry(file.Path,file.Before))))
            throw new IOException("A seleção de remoção P2P é inválida.");
        if(s.Automatic&&!s.Deferred)throw new IOException("Registro automático inválido.");
        if(s.Deferred&&(s.Mode!="installed-zip"||s.Size<0||s.Size>P2PPack.MaxTotal||(s.PayloadHash==null?s.Size!=0:!P2PPack.HashValid(s.PayloadHash)||s.Size==0))||s.SelectedMods!=null&&(s.SelectedMods.Length>1000||s.SelectedMods.Any(id=>!Regex.IsMatch(id??"",@"\A[A-Za-z0-9_-]{1,120}\z"))))throw new IOException("Registro antecipado inválido.");
        if(s.Mode!=null&&s.Mode!="installed-zip"||s.Mode=="installed-zip"&&!s.Deferred&&(s.Size<=0||s.Size>P2PPack.MaxTotal))throw new IOException("Registro de pacote instalado inválido.");
        if(s.ReceiptId!=null&&!Regex.IsMatch(s.ReceiptId,"\\A[a-f0-9]{32}\\z"))throw new IOException("Recibo de pacote inválido.");
    }
    internal string Folder(P2PSession s){
        Validate(s);
        string project=InstalledSnapshot.Hash(Encoding.UTF8.GetBytes(Root.ToUpperInvariant())).Substring(0,16);
        return Safe.In(Store,s.Lifecycle?"v2-"+project+"/"+s.Id:s.Id);
    }
    internal string PrivateFolder(P2PSession s){Validate(s);return Safe.In(Root,"received");}
    internal void Start(Action<string> report,string testExe=null,string excludeFolder=null){
        if(!System.Threading.Monitor.IsEntered(startGate))CleanupCompletedTransfers();
        lock(startGate)StartCore(report,testExe,excludeFolder);
    }
    void StartCore(Action<string> report,string testExe,string excludeFolder){
        if(disposed)throw new ObjectDisposedException("P2PService");
        if(Engine.Running)return;
        try{
            CleanupPreparation();
            Engine.Start(testExe??SyncthingEngine.Ensure(Root,report));
            if(disposed)throw new ObjectDisposedException("P2PService");
            lock(manifestsLock)allowedManifests.Clear();
            foreach(var session in SnapshotSessions()){
                RestoreSession(session,session.Id==excludeFolder);
            }
            RestoreAcceptanceName();
            if(pump!=null)pump.Dispose();pump=new Timer(_=>Pump(),null,1000,1000);
        }catch{Engine.Dispose();throw;}
    }
    void RefreshSessions(){
        receivers=Sessions.Where(s=>!s.Sender).ToArray();
        installedSessions=Sessions.Where(s=>s.Mode=="installed-zip").ToArray();
    }
    internal P2PSession[] SnapshotSessions(){lock(Sessions)return Sessions.ToArray();}
    internal bool NeedsSharingConnection(){
        return NeedsDiagnosticConnection()||SnapshotSessions().Any(s=>
            !s.Completed&&(!s.Discarded||s.Sender)||!s.TransportReleased&&Directory.Exists(Folder(s))||s.CleanupPending||
            s.Lifecycle&&(s.Sender?s.Recipients.Any(peer=>!peer.ReceiptClosed):!s.ReceiptClosed)||
            !s.Sender&&s.Completed&&!s.ListImported);
    }
    volatile bool pendingStateWrite;
    void Save(){
        lock(Sessions){
            pendingStateWrite=true;
            Safe.WriteJson(statePath,Sessions);
            pendingStateWrite=false;
            RefreshSessions();
        }
    }
    // Keep recent history for diagnostics and replay detection. At capacity
    // reclaim only finalized entries whose transport and receipts are closed.
    internal bool HasSessionRoom(){
        lock(Sessions){
            if(Sessions.Count<100)return true;
            int index=Sessions.FindIndex(s=>s.Mode=="installed-zip"&&s.TransportReleased&&!s.CleanupPending&&
                !s.SyncBackupAvailable&&s.Stage==null&&(s.Discarded&&!s.Sender||s.Completed&&(s.HistoryDismissed||!s.HasSyncDifferences&&!s.PartialSync))&&
                (s.Sender||s.Discarded||s.ListImported&&s.InstallArtifactsCleaned)&&
                (!s.Lifecycle||(s.Sender?s.Recipients.All(p=>p.ReceiptClosed):s.ReceiptClosed)));
            if(index<0)return false;
            ForgetSession(Sessions[index]);
            return true;
        }
    }
    internal void DismissCompletedTransfer(P2PSession session){
        lock(Sessions){
            if(!Sessions.Contains(session)||!session.Completed||session.Discarded||session.HistoryDismissed)return;
            if(session.AwaitingProjectSave&&RegisterProject!=null)return;
            session.HistoryDismissed=true;
            try{Save();}
            catch{session.HistoryDismissed=false;throw;}
        }
        TryCleanupCompletedTransfer(session);
    }
    internal void CancelSend(P2PSession session){
        lock(session){
            if(!SnapshotSessions().Contains(session)||!session.Sender||session.Completed||session.Discarded)return;
            session.Discarded=true;
            try{Save();}
            catch{session.Discarded=false;throw;}
        }
    }
    void CleanCanceledSend(P2PSession session){
        lock(startGate){
            // Keep only the signed control channels while the receiver is offline.
            // Losing connectivity alone is never evidence of cancellation.
            if(session.AwaitingCancelReceipt){
                foreach(var peer in session.Recipients.Where(p=>!p.ReceiptClosed&&!Terminal(p.Phase))){
                    var notice=ReadNotice(session,peer);
                    if(notice!=null&&Terminal(notice.Phase)){
                        peer.Phase=notice.Phase;
                        Save();
                    }else PublishHostDecision(session,peer.Device,HostCanceled);
                }
            }
            if(session.Stage!=null){Engine.RemoveFolder(session.Id);return;}
            TryCleanupCompletedTransfer(session);
            if(!session.TransportReleased||session.CleanupPending)return;
            if(session.AwaitingCancelReceipt){
                if(!AllRecipientsFinished(session))return;
                FinishOutgoingReceipts(session);
                if(session.AwaitingCancelReceipt)return;
            }else foreach(var recipient in session.Recipients)CloseReceipt(session,recipient.Device);
            // ReceiptClosed may already have been persisted before a restart.
            CloseHostDecision(session);
            ForgetSession(session);
        }
    }
    void AddSession(P2PSession session){lock(Sessions){session.CreatedUtc=DateTime.UtcNow.ToString("o");Sessions.Add(session);try{Save();}catch{Sessions.Remove(session);throw;}}}
    void ForgetSession(P2PSession session){
        lock(Sessions){
            int index=Sessions.IndexOf(session);
            if(index<0)return;
            Sessions.RemoveAt(index);
            try{Save();}
            catch{Sessions.Insert(index,session);throw;}
        }
    }
    internal void EnableInstalledReceive(FixedCatalog catalog,string appData,bool fixture=false){installedCatalog=catalog;installedData=appData;installedFixture=fixture;CleanupCompletedTransfers();}
    void Pump(){
        if(disposed||Interlocked.Exchange(ref pumping,1)!=0)return;
        try{
            if(pendingStateWrite)Save();
            CleanupCompletedTransfers();
            try{DetectAcceptances();}catch(Exception ex){OnlineDiagnostics.Record("p2p.accept.waiting",null,ex.GetType().Name);}
            try{ObserveConnectionDiagnostics(DateTime.UtcNow);}catch(Exception ex){OnlineDiagnostics.Record("p2p.diagnostic.observe",null,ex.GetType().Name);}
            var transfers=installedSessions;
            try{TrackConnections(transfers);}catch(System.Net.WebException){/* Preserve the last observed connection. */}
            foreach(var session in transfers){
                if(disposed)break;
                try{ProcessInstalled(session);}
                catch(System.Net.WebException){/* The transport can reconnect without changing the installation state. */}
                catch(Exception ex){if(session.Stage==null){ReportDiagnosticFailure(session,"transfer_failed",ex);session.Error=ex.Message;Save();}}
            }
            TryDiagnosticIo(()=>ProcessDiagnosticTransfers(transfers));
            foreach(var s in receivers){if(disposed)break;if(s.Paused||s.Mode=="installed-zip")continue;try{if(File.Exists(Safe.In(Folder(s),"pack.json")))AllowFiles(s);}catch(Exception ex){OnlineDiagnostics.Record("p2p.waiting",null,"Aguardando manifesto conferido.",new{ErrorType=ex.GetType().Name});}}
        }
        catch(IOException ex){OnlineDiagnostics.Record("p2p.poll.io",null,ex.GetType().Name);}
        catch(UnauthorizedAccessException ex){OnlineDiagnostics.Record("p2p.poll.io",null,ex.GetType().Name);}
        finally{Interlocked.Exchange(ref pumping,0);}
    }
    internal P2PSession ShareInstalled(GeneralModState state,IEnumerable<string> ids,FixedCatalog catalog,string appData,bool includeConfigs,Action<string> report){
        if(!Engine.Running||!HasSessionRoom())throw new IOException("Inicie a conexão ou remova compartilhamentos antigos.");
        var s=new P2PSession{Id="ml-"+Guid.NewGuid().ToString("N"),Sender=true,Mode="installed-zip"};
        string folder=FolderForNew(s.Id);
        if(!String.IsNullOrEmpty(state.Destination)&&Path.GetFullPath(folder).StartsWith(Path.GetFullPath(state.Destination).TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase))throw new IOException("A transferência deve ficar fora da pasta do jogo.");
        Directory.CreateDirectory(folder);string zip=Safe.In(folder,"pack.zip");
        string preparation=Safe.In(Root,"creating.json");Safe.WriteJson(preparation,new{Id=s.Id});
        try{
            var manifest=InstalledSnapshot.Create(zip,state,ids,catalog,appData,includeConfigs,report,true,includeUpdatePreferences:true);
            s.Name=manifest.Name;s.Hash=Safe.Hash(zip);s.Size=new FileInfo(zip).Length;
            Engine.ConfigureFolder(s.Id,folder,s.Name,true);AddSession(s);return s;
        }catch{Sessions.Remove(s);try{Engine.RemoveFolder(s.Id);}catch(Exception){}try{P2PPack.DeleteSnapshot(folder);}catch(Exception){}throw;}
        finally{Safe.NoLinks(preparation);if((Sessions.Any(x=>x.Id==s.Id)||!Directory.Exists(folder))&&File.Exists(preparation))File.Delete(preparation);}
    }
    void CleanupPreparation(){
        string marker=Safe.In(Root,"creating.json");Safe.NoLinks(marker);if(!File.Exists(marker))return;
        if(new FileInfo(marker).Length>1024)throw new IOException("Registro de preparação inválido.");
        var record=Safe.Json.Deserialize<Dictionary<string,string>>(File.ReadAllText(marker));string id;
        if(record==null||record.Count!=1||!record.TryGetValue("Id",out id)||!Regex.IsMatch(id??"","\\Aml-[a-f0-9]{32}\\z"))throw new IOException("Registro de preparação inválido.");
        if(!Sessions.Any(s=>s.Id==id))P2PPack.DeleteSnapshot(Safe.In(Store,id));File.Delete(marker);
    }
    string FolderForNew(string id){return Safe.In(Store,id);}
    internal InstalledSnapshotManifest InstalledManifest(P2PSession s){
        if(s.ReceiptId==null||installedCatalog==null)throw new IOException("O pacote ainda não foi instalado.");
        return new InstalledSnapshotInstaller(s.Destination,installedData,installedCatalog,installedFixture).ReadManifest(s.ReceiptId);
    }
    internal void RetryInstalled(P2PSession s,string destination,P2PReceiveOptions reviewed=null){
        lock(s){
        if(s.Mode!="installed-zip"||s.Sender||s.Completed)throw new IOException("Selecione um pacote recebido ainda não instalado.");
        if(s.Stage!=null)throw new IOException("A instalação já começou. Aguarde terminar.");
        if(s.Discarded)throw new IOException("Este recebimento foi descartado. Use um novo convite.");
        if((s.TransactionId!=null||s.CompareBeforePack&&HasSyncChoice(s))&&!String.Equals(s.Destination,destination,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Retome a instalação na pasta original.");
        if(!Directory.Exists(destination))throw new IOException("Escolha uma pasta de instalação existente.");Safe.NoLinks(destination);
        if(reviewed!=null){
            if(!s.ModsOnly||s.ReceiveOptions==null||!s.ReceiveOptions.NeedsReview||!reviewed.UseHostVersions)
                throw new IOException("Este recebimento não está aguardando revisão.");
            s.ReceiveOptions=reviewed;
        }
        s.Destination=Path.GetFullPath(destination);
        s.AutoInstall=true;s.Error=null;s.Held=false;s.RecoveryPending=false;s.Paused=false;
        Engine.Pause(s.Id,false);Save();
        }
    }
    internal void MarkImported(string receipt){foreach(var session in SnapshotSessions().Where(s=>!s.Sender&&s.Completed&&s.ReceiptId==receipt))session.ListImported=true;Save();}
    void ProcessInstalled(P2PSession s){
        lock(s)ProcessInstalledLocked(s);
    }
    void ProcessInstalledLocked(P2PSession s){
        if(s.Sender&&s.Discarded){CleanCanceledSend(s);return;}
        if(s.Lifecycle&&s.Sender){ProcessOutgoing(s);return;}
        if(!s.Sender&&s.Completed&&s.Stage==null){
            PublishProject(s);
            if(s.ModsOnly&&s.Phase!="installed"){
                if(!s.ListImported)return;
                SetPhase(s,"installed");
            }
        }
        if(s.Lifecycle&&(s.Completed||s.Discarded)){if(s.Stage==null)FinishIncoming(s);return;}
        if(!s.Sender&&s.CompareBeforePack&&s.DecisionDevice!=s.Peer)ReceiveHostDecision(s);
        if(!s.Sender&&s.CompareBeforePack&&(s.HostStopped||HasCancelNotice(s,Engine.Device))){
            s.HostStopped=true;
            if(s.Stage==null)DiscardIncoming(s);
            return;
        }
        if(!s.Sender&&s.CompareBeforePack&&s.Phase==null&&s.PayloadHash==null&&s.AutoInstall&&
            !s.Paused&&!s.Held&&!s.RecoveryPending&&s.Error==null&&HasSyncChoice(s)&&DateTime.UtcNow>=s.NextChoiceScanUtc&&
            !HostAcknowledgedChoice(ReadHostDecision(s,Engine.Device))){
            s.NextChoiceScanUtc=DateTime.UtcNow.AddSeconds(5);
            ScanSyncFolder(ReceiptFolderId(s,Engine.Device),ChoiceName);
        }
        if(s.Lifecycle&&!s.Sender&&(s.Phase!=null||s.CompareBeforePack))PublishNotice(s);
        if(!s.Sender&&s.Stage!=null)return;
        if(s.Completed){
            if(!Directory.Exists(Folder(s)))return;
            if(!s.Sender){
                if(s.Peer==null)return;
                var remote=Engine.Get("db/completion?folder="+s.Id+"&device="+s.Peer);
                // Keep advertising the received index until the sender acknowledges delivery by unsharing.
                if(!remote.ContainsKey("remoteState")||Convert.ToString(remote["remoteState"])!="notSharing")return;
                s.TransportReleased=true;Save();
            }
            TryCleanupCompletedTransfer(s);return;
        }
        if(s.Paused||s.Held||s.RecoveryPending||s.Discarded||s.Error!=null)return;
        if(s.Sender){
            if(s.Deferred&&!DeferredPrepared(s)){
                if(s.Peer!=null)StartDeferredPreparation(s,()=>RecipientReady(s,s.Peer));
                return;
            }
            if(s.Peer==null)return;
            var completion=Engine.Get("db/completion?folder="+s.Id+"&device="+s.Peer);
            if(!completion.ContainsKey("remoteState")||Convert.ToString(completion["remoteState"])!="valid"||!completion.ContainsKey("globalBytes")||Convert.ToInt64(completion["globalBytes"])<s.Size||Convert.ToDouble(completion["completion"])<100||Convert.ToInt64(completion["needBytes"])!=0)return;
            // Unshare first: deleting the sender's temporary ZIP must not delete the receiver's copy.
            Engine.RemoveFolder(s.Id);s.Completed=true;s.TransportReleased=true;Save();TryCleanupCompletedTransfer(s);return;
        }
        if(!s.AutoInstall||installedCatalog==null||installedData==null||s.Stage!=null)return;
        if(s.CompareBeforePack&&!HasSyncChoice(s)){
            if(HasSyncPreview(s)&&s.SyncMode==0){
                if(s.AutoSyncOnClean)StartCleanSync(s);
                else NotifyChoice(s);
            }
            return;
        }
        if(s.Deferred&&!ResolveDeferred(s))return;
        string zip=Safe.In(Folder(s),"pack.zip");
        if(!File.Exists(zip)||new FileInfo(zip).Length!=s.Size)return;
        StartInstall(s,zip);
    }
    void CleanupTransport(P2PSession s,bool retry=true){
        lock(startGate){
        Engine.RemoveFolder(s.Id);
        bool installed=s.Mode=="installed-zip";
        Action release=()=>{
            if(!installed){if(retry)P2PPack.DeleteSnapshot(Folder(s));else P2PPack.DeleteSnapshot(Folder(s),0);return;}
            ValidateCleanupTarget(s);
            ReleaseInstalledPayload(Folder(s));
        };
        try{release();}
        catch(IOException ex){
            if(!retry||installed&&((ex.HResult&0xffff)!=32||!Directory.Exists(Folder(s))||Directory.EnumerateFileSystemEntries(Folder(s)).Any()))throw;
            if(SnapshotSessions().Any(other=>other.Id!=s.Id&&!other.Completed&&!other.Discarded&&!other.Paused))throw;
            // A stopped Windows watcher may retain the empty root. Restart only our idle helper.
            string executable=Engine.Executable;Engine.Dispose();
            try{release();}
            finally{if(!disposed)Start(_=>{},executable,s.Id);}
        }
        if(installed&&!s.AwaitingCancelReceipt)CloseHostDecision(s);
        }
    }
    internal P2PSession Share(GeneralModState state,IEnumerable<string> ids,FixedCatalog catalog,DownloadCache cache,Action<string> report){
        if(!Engine.Running||!HasSessionRoom())throw new IOException("Inicie a conexão ou remova compartilhamentos antigos.");
        var session=new P2PSession{Id="ml-"+Guid.NewGuid().ToString("N"),Sender=true};
        // Never allow exporting original archives directly from the active destination tree.
        string folder=Safe.In(Store,session.Id);
        if(!String.IsNullOrEmpty(state.Destination)&&Path.GetFullPath(folder).StartsWith(Path.GetFullPath(state.Destination).TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase))throw new IOException("A pasta de compartilhamento deve ficar fora da instalação do jogo.");
        try{
            var pack=P2PPack.Create(folder,state,ids,catalog,cache,report);session.Name=pack.Name;session.Hash=Safe.Hash(Safe.In(folder,"pack.json"));
            Engine.ConfigureFolder(session.Id,folder,session.Name,true);AddSession(session);return session;
        }catch{
            Sessions.Remove(session);try{Engine.RemoveFolder(session.Id);}catch(Exception){}
            try{P2PPack.DeleteSnapshot(folder);}catch(Exception){}throw;
        }
    }
    internal bool InvitationOpen(P2PSession session){
        return session!=null&&session.Sender&&!session.Completed&&!session.Discarded&&
            session.Peer==null&&session.Recipients.Length<(session.CompareBeforePack?1:3);
    }
    internal string OpenInvitation(P2PSession session){
        if(session==null)return null;
        lock(session)return Engine.Running&&InvitationOpen(session)&&SnapshotSessions().Contains(session)?Invitation(session):null;
    }
    internal string Invitation(P2PSession session){
        var invite=new P2PInvite{Schema=session.CompareBeforePack?3:session.Lifecycle?2:1,Kind=session.Sender?"offer":"accept",Device=Engine.Device,
            Folder=session.Id,ManifestHash=session.Hash,Name=session.Name,Mode=session.Mode,Size=session.Deferred?0:session.Size,Deferred=session.Deferred,Automatic=session.Automatic};
        if(session.Sender&&session.Mode=="installed-zip"){
            invite.Game=P2PInvite.CyberpunkFolder(session.Destination)==null?"generic":P2PInvite.CyberpunkGame;
            invite.SuggestHostFolder(session.Destination);
            invite.RelayDevice=Engine.InviteRelayDevice;
        }
        return invite.Encode();
    }
    internal P2PSession Accept(string code,string destination=null,bool autoInstall=false,P2PReceiveOptions options=null,bool autoSyncOnClean=false){
        var invite=P2PInvite.Decode(code);if(invite.Kind!="offer")throw new IOException("Cole o convite de quem está enviando o pacote.");
        // Reserve the invitation through registration. Two simultaneous pastes must
        // never create duplicate entries or roll back each other's transport.
        lock(startGate)return AcceptCore(invite,destination,autoInstall,options,autoSyncOnClean);
    }
    P2PSession AcceptCore(P2PInvite invite,string destination,bool autoInstall,P2PReceiveOptions options,bool autoSyncOnClean){
        if(!Engine.Running||invite.Device==Engine.Device)throw new IOException("Use o convite do outro computador.");
        var existing=SnapshotSessions().FirstOrDefault(s=>s.Id==invite.Folder);
        if(existing!=null){
            if(existing.Discarded)throw new IOException("Este recebimento foi descartado. Use um novo convite.");
            if(existing.Hash!=invite.ManifestHash||existing.Sender||existing.Peer!=invite.Device||existing.Deferred!=invite.Deferred||existing.Lifecycle!=(invite.Schema>=2)||existing.CompareBeforePack!=(invite.Schema==3)||existing.Mode!=invite.Mode||(!existing.Deferred&&existing.Size!=invite.Size))throw new IOException("Este convite conflita com outro compartilhamento.");
            if(existing.Automatic!=invite.Automatic&&(existing.Automatic||!invite.Automatic||existing.Completed))
                throw new IOException("Use o convite atualizado enviado pelo amigo.");
            if(invite.RelayDevice!=null&&invite.RelayDevice!=existing.RelayDevice&&!existing.Completed&&!existing.Held&&!existing.Paused){
                Engine.ConfigurePeerWithRelay(existing.Peer,invite.RelayDevice);
                existing.RelayDevice=invite.RelayDevice;Save();
            }
            if(existing.Automatic!=invite.Automatic){
                existing.Automatic=true;AdvertiseAcceptance(existing);Engine.ConfigureFolder(existing.Id,Folder(existing),ReceiveLabel(existing),false,existing.Peer);if(existing.Paused)Engine.Pause(existing.Id,true);Save();RefreshAcceptance(existing);
            }else if(existing.Automatic&&!existing.Completed&&!existing.Held&&!existing.Paused&&existing.PayloadHash==null&&
                !HasSyncPreview(existing)&&ReadHostDecision(existing,Engine.Device)==null){
                Engine.EnsurePeer(existing.Peer);
                if(Convert.ToString(Engine.Get("config/devices/"+Engine.Device)["name"])!=ReceiveLabel(existing)){
                    AdvertiseAcceptance(existing);
                    RefreshAcceptance(existing);
                }
            }
            ReceiveHostDecision(existing);
            return existing;
        }
        if(!HasSessionRoom())throw new IOException("Remova compartilhamentos antigos antes de receber outro.");
        if(autoInstall&&invite.Game==P2PInvite.CyberpunkGame&&P2PInvite.CyberpunkFolder(destination)==null)
            throw new IOException("Escolha a pasta do Cyberpunk 2077 que contém bin\\x64\\Cyberpunk2077.exe.");
        if(invite.Mode=="installed-zip"&&autoInstall){if(String.IsNullOrWhiteSpace(destination)||!Directory.Exists(destination))throw new IOException("Escolha a pasta de instalação antes de receber.");Safe.NoLinks(destination);}
        var session=new P2PSession{ReceiveOptions=options,Id=invite.Folder,Name=invite.Name,Hash=invite.ManifestHash,Peer=invite.Device,Mode=invite.Mode,Size=invite.Size,Deferred=invite.Deferred,Automatic=invite.Automatic,Lifecycle=invite.Schema>=2,CompareBeforePack=invite.Schema==3,Destination=destination,AutoInstall=autoInstall,RelayDevice=invite.RelayDevice};
        session.AutoSyncOnClean=autoSyncOnClean&&session.AutoInstall&&session.CompareBeforePack;
        string folder=Folder(session);
        ValidateCleanupTarget(session);
        if(File.Exists(folder)||Directory.Exists(folder))throw new IOException("A pasta de recebimento já existe. O conteúdo foi preservado.");
        Directory.CreateDirectory(folder);
        try{
            // Receive the pinned manifest first. Other remote files are ignored until its allow-list is validated.
            File.WriteAllText(Safe.In(folder,".stignore"),invite.Mode=="installed-zip"?(invite.Deferred?DeferredIgnores(session):"!pack.zip\n*\n"):"!pack.json\n*\n",new UTF8Encoding(false));
            AdvertiseAcceptance(session);
            Engine.ConfigurePeerWithRelay(session.Peer,session.RelayDevice);
            Engine.ConfigureFolder(session.Id,folder,ReceiveLabel(session),false,session.Peer);
            if(session.Lifecycle)ConfigureReceipt(session,session.Peer,false);
            ReceiveHostDecision(session);
            AddSession(session);
        }catch{
            try{
                if(session.Lifecycle)CloseReceipt(session,Engine.Device);
                CloseHostDecision(session);
                Engine.RemoveFolder(session.Id);
                ReleaseInstalledPayload(folder);
            }catch(Exception cleanup){
                OnlineDiagnostics.Record("p2p.accept.cleanup",null,cleanup.GetType().Name);
            }
            throw;
        }
        return session;
    }
    internal P2PSession Authorize(string code){
        var answer=P2PInvite.Decode(code);if(answer.Kind!="accept")throw new IOException("Cole a resposta enviada por seu amigo.");
        var s=SnapshotSessions().SingleOrDefault(x=>x.Id==answer.Folder&&x.Sender);
        if(s==null)throw new IOException("A resposta não pertence a um envio ativo.");
        lock(s){
            if(answer.Schema!=(s.CompareBeforePack?3:s.Lifecycle?2:1)||s.Completed||s.Discarded||s.Hash!=answer.ManifestHash||s.Mode!=answer.Mode||s.Deferred!=answer.Deferred||s.Automatic!=answer.Automatic||(!s.Deferred&&s.Size!=answer.Size)||answer.Device==Engine.Device)throw new IOException("A resposta não pertence a um envio ativo.");
            if(s.Lifecycle){
                if(s.Recipients.Any(peer=>peer.Device==answer.Device))return s;
                if(s.Recipients.Length>=(s.CompareBeforePack?1:3))throw new IOException("Este convite já atingiu o limite de destinatários. Crie outro compartilhamento.");
                lock(startGate)AddRecipient(s,answer.Device);
                if(s.CompareBeforePack)ConnectionDiagnosticPhase(s.Id,HostApproved);
                return s;
            }
            if(s.Peer!=null&&s.Peer!=answer.Device)throw new IOException("Este convite já está vinculado a outro amigo. Crie outro compartilhamento.");
            Engine.ConfigurePeer(answer.Device);Engine.ConfigureFolder(s.Id,Folder(s),s.Name,true,answer.Device);if(s.Paused)Engine.Pause(s.Id,true);s.Peer=answer.Device;Save();return s;
        }
    }
    internal P2PManifest AllowFiles(P2PSession s){
        lock(manifestsLock){
        P2PManifest approved;if(allowedManifests.TryGetValue(s.Id,out approved))return approved;
        var m=P2PPack.Read(Folder(s),s.Hash);
        var ignores=new List<string>{"!pack.json"};ignores.AddRange(m.Files.Select(f=>"!"+f.File));ignores.Add("*");
        string text=String.Join("\n",ignores)+"\n",path=Safe.In(Folder(s),".stignore");
        if(!File.Exists(path)||File.ReadAllText(path)!=text){
            Engine.Request("POST","db/ignores?folder="+s.Id,new{ignore=ignores});
        }
        allowedManifests.Add(s.Id,m);return m;
        }
    }
    internal void Pause(P2PSession s){lock(s){if(s.Stage!=null&&!s.Sender||s.Completed||s.Discarded||s.Held)throw new IOException("A transferência terminou ou a instalação já começou; aguarde terminar.");Engine.Pause(s.Id,!s.Paused);s.Paused=!s.Paused;Save();}}
    internal HashSet<string> ConnectedPeers(){
        return new HashSet<string>(ConnectedRoutes().Keys,StringComparer.Ordinal);
    }
    Dictionary<string,string> ConnectedRoutes(){
        var connections=Engine.Get("system/connections")["connections"] as Dictionary<string,object>;
        var routes=new Dictionary<string,string>(StringComparer.Ordinal);
        if(connections==null)return routes;
        foreach(var pair in connections){
            var info=pair.Value as Dictionary<string,object>;
            object active,kind;
            if(info==null||!info.TryGetValue("connected",out active)||!Convert.ToBoolean(active))continue;
            string type=info.TryGetValue("type",out kind)?Convert.ToString(kind):"";
            routes[pair.Key]=type.StartsWith("relay-",StringComparison.Ordinal)?"relay":
                type.StartsWith("tcp-",StringComparison.Ordinal)?"tcp":
                type.StartsWith("quic-",StringComparison.Ordinal)?"quic":"unknown";
        }
        return routes;
    }
    static bool HasConnectedPeer(P2PSession session,HashSet<string> peers){
        if(session.Discarded)return false;
        if(session.Sender&&session.Lifecycle)
            return session.Recipients.Any(peer=>!peer.ReceiptClosed&&peers.Contains(peer.Device));
        return !session.ReceiptClosed&&session.Peer!=null&&(!session.Completed||session.Lifecycle)&&peers.Contains(session.Peer);
    }
    void TrackConnections(P2PSession[] transfers){
        var tracked=transfers.Where(s=>!s.HistoryDismissed&&(s.Peer!=null||s.Recipients.Length>0)&&
            (!s.Completed||s.ConnectionObserved)).ToArray();
        if(tracked.Length==0)return;
        var routes=ConnectedRoutes();
        var peers=new HashSet<string>(routes.Keys,StringComparer.Ordinal);
        string stamp=DateTime.UtcNow.ToString("o");
        lock(Sessions){
            bool changed=false;
            foreach(var s in tracked){
                bool connected=HasConnectedPeer(s,peers);
                if(connected==s.ConnectionObserved)continue;
                s.ConnectionObserved=connected;
                if(connected){
                    var route=s.Sender&&s.Lifecycle
                        ?String.Join(",",s.Recipients.Where(peer=>!peer.ReceiptClosed&&peers.Contains(peer.Device))
                            .Select(peer=>routes[peer.Device]).Distinct())
                        :routes[s.Peer];
                    OnlineDiagnostics.Record("p2p.connection.route",null,"Transporte P2P conectado.",
                        new{Id=DiagnosticId(s.Id),Route=route});
                    if(s.ConnectedUtc!=null)continue;
                    s.ConnectedUtc=stamp;
                }
                else s.DisconnectedUtc=stamp;
                changed=true;
            }
            if(changed)Save();
        }
    }
    internal P2PTransferStatus TransferStatus(P2PSession s,HashSet<string> peers=null){
        Validate(s);
        bool connected=HasConnectedPeer(s,peers??ConnectedPeers());
        if(s.Lifecycle&&s.Sender)return OutgoingStatus(s,connected);
        var result=new P2PTransferStatus{Connected=connected};
        if(s.Completed){result.Percent=100;return result;}
        if(s.Phase!=null&&s.Phase!="discarded")result.Percent=100;
        if(s.Peer==null)return result;
        result.HostDecision=ReadHostDecision(s,Engine.Device,out result.HostScan);
        if(!connected)return result;
        var completion=Engine.Get("db/completion?folder="+s.Id+"&device="+s.Peer);
        result.Accepted=completion.ContainsKey("remoteState")&&(Convert.ToString(completion["remoteState"])=="valid"||Convert.ToString(completion["remoteState"])=="paused");
        result.RemotePaused=completion.ContainsKey("remoteState")&&Convert.ToString(completion["remoteState"])=="paused";
        if(s.Paused||result.Percent==100)return result;
        long size=s.Size;
        if(size==0){
            if(s.Sender||!s.Deferred||s.Discarded||s.Held||s.RecoveryPending||s.Error!=null||
                !result.Accepted||s.CompareBeforePack&&!HasSyncChoice(s))return result;
            // The ZIP may be indexed before ready.json. Only ResolveDeferred can authorize the size and hash.
            Dictionary<string,object> index;
            try{index=Engine.Get("db/file?folder="+s.Id+"&file=pack.zip");}
            catch(System.Net.WebException ex){
                var response=ex.Response as System.Net.HttpWebResponse;
                if(response==null||response.StatusCode!=System.Net.HttpStatusCode.NotFound)throw;
                response.Dispose();return result;
            }
            object value;
            var global=index!=null&&index.TryGetValue("global",out value)?value as Dictionary<string,object>:null;
            if(global==null||!global.TryGetValue("size",out value)||!Int64.TryParse(Convert.ToString(value),out size)||
                size<=0||size>P2PPack.MaxTotal||global.TryGetValue("deleted",out value)&&Convert.ToBoolean(value))return result;
            result.PackIndexed=true;
            if(File.Exists(Safe.In(Folder(s),"pack.zip"))){result.Percent=99;return result;}
        }
        else if(s.Sender)result.Percent=(int)Math.Max(0,Math.Min(99,Convert.ToDouble(completion["completion"])));
        else{var local=Engine.Get("db/status?folder="+s.Id);long global=Convert.ToInt64(local["globalBytes"]),needed=Convert.ToInt64(local["needBytes"]);result.Percent=global==0?0:(int)Math.Max(0,Math.Min(99,(size-needed)*100.0/size));}
        long partial=PartialBytes(s,downloadSize:size);if(partial>0)result.Percent=Math.Max(result.Percent,(int)Math.Min(99,partial*100.0/size));
        return result;
    }
    long PartialBytes(P2PSession s,string recipient=null,long downloadSize=0){
        // Syncthing's needBytes counts unfinished files, not their downloaded blocks.
        var events=Engine.Request("GET","events?events="+(s.Sender?"RemoteDownloadProgress":"DownloadProgress")+"&limit=16&timeout=0",null) as System.Collections.IEnumerable;
        if(events==null)return 0;
        foreach(var entry in events.Cast<object>().OfType<Dictionary<string,object>>().Reverse()){
            var data=entry["data"] as Dictionary<string,object>;if(data==null)continue;object folderRaw,fileRaw;
            if(s.Sender){
                if(Convert.ToString(data["folder"])!=s.Id||Convert.ToString(data["device"])!=(recipient??s.Peer))continue;
                var files=data["state"] as Dictionary<string,object>;if(files==null||!files.TryGetValue("pack.zip",out fileRaw))return 0;
                var file=Engine.Get("db/file?folder="+s.Id+"&file=pack.zip")["local"] as Dictionary<string,object>;
                return file!=null&&file.ContainsKey("blockSize")?Math.Min(s.Size,Convert.ToInt64(fileRaw)*Convert.ToInt64(file["blockSize"])):0;
            }
            if(!data.TryGetValue(s.Id,out folderRaw))return 0;
            var folder=folderRaw as Dictionary<string,object>;if(folder==null||!folder.TryGetValue("pack.zip",out fileRaw))return 0;
            var progress=fileRaw as Dictionary<string,object>;return progress!=null&&progress.ContainsKey("bytesDone")?Math.Min(downloadSize,Convert.ToInt64(progress["bytesDone"])):0;
        }
        return 0;
    }
    internal void Remove(P2PSession s){
        lock(s)lock(startGate){
        Validate(s);
        if(s.Stage!=null)throw new IOException("Aguarde a preparação terminar.");
        s.AutoInstall=false;s.Paused=true;Save();
        if(s.Lifecycle&&s.Sender)foreach(var recipient in s.Recipients)CloseReceipt(s,recipient.Device);
        if(!s.Completed)Engine.Pause(s.Id,true);
        CleanupTransport(s);ForgetSession(s);
        lock(manifestsLock)allowedManifests.Remove(s.Id);
        if(s.Peer!=null&&!SnapshotSessions().Any(other=>other.Peer==s.Peer||other.Recipients.Any(p=>p.Device==s.Peer)))Engine.Request("DELETE","config/devices/"+s.Peer,null);
        // Only this session's transport snapshot is removed; private imports, originals and installations remain.
        }
    }
    public void Dispose(){disposed=true;var cleanup=Interlocked.Exchange(ref cleanupRetry,null);if(cleanup!=null)cleanup.Dispose();if(pump!=null){pump.Dispose();pump=null;}Engine.Dispose();}
}
