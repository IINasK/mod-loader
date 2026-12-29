using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text;
using System.Threading.Tasks;

internal sealed class P2PRecipient {
    public string Device;
    public volatile string Phase;
    public bool ReceiptClosed, SupportsGeneratedConfigs, SupportsConfigPreview, SupportsModsOnly;
    [System.Web.Script.Serialization.ScriptIgnore] public volatile string SyncChoicePhase;
    [System.Web.Script.Serialization.ScriptIgnore] public volatile P2PSyncProgress ComparisonProgress;
    [System.Web.Script.Serialization.ScriptIgnore] public volatile P2PInstallProgress InstallProgress;
}

public sealed class P2PInstallProgress {
    public readonly bool Writing;
    public readonly int Done, Total;
    public readonly string File;
    internal P2PInstallProgress(bool writing,int done,int total,string file){
        Writing=writing;Done=done;Total=total;File=file;
    }
}

internal sealed class P2PRecipientProgress {
    internal string Caption;
    internal int Percent;
    internal bool Finished,Indeterminate;
}

internal sealed partial class P2PService {
    sealed class InstallNotice {
        public int LocalSkipped;
        public string LocalSkippedTag;
        public string Phase, Hash, Tag, ProgressTag, GeneratedConfigTag, ConfigPreviewTag, ModsOnlyTag;
        public bool Writing;
        public int Done, Total;
    }

    static readonly string[] NoticePhases = { "review", "installing", "retry", "installed", "discarded" };
    static bool ChoiceNotice(string phase){return phase=="choosing"||phase=="comparing"||phase=="choice_sent"||phase=="choice_failed";}
    static readonly string EmptyHash = new string('0', 64);
    volatile GeneralModState preparationState;
    int installing;

    internal void SetPreparationState(GeneralModState state) {
        var copy=state==null?null:Safe.Json.Deserialize<GeneralModState>(Safe.Json.Serialize(state));
        if(copy!=null){copy.TemplateId=state.TemplateId;copy.ProjectName=state.ProjectName;}
        preparationState=copy;
    }

    string ReceiptFolderId(P2PSession session, string recipient) {
        return "ml-" + InstalledSnapshot.Hash(Encoding.UTF8.GetBytes("install-status\n" + session.Id + "\n" + recipient)).Substring(0, 32);
    }

    string NoticeDirectory(P2PSession session, string recipient) {
        return Safe.In(Root, "transfer-status/" + ReceiptFolderId(session, recipient));
    }

    void ConfigureReceipt(P2PSession session, string remote, bool host) {
        string recipient = host ? remote : Engine.Device;
        string folder = NoticeDirectory(session, recipient);
        Directory.CreateDirectory(folder);
        string ignore=Safe.In(folder,".stignore");
        string rules=session.CompareBeforePack?"!status.json\n!sync-choice.json\n*\n":"!status.json\n*\n";
        Safe.NoLinks(ignore);
        if(!File.Exists(ignore))File.WriteAllText(ignore,rules);
        else if(new FileInfo(ignore).Length>128||File.ReadAllText(ignore)!=rules)
            throw new IOException("As regras da pasta de status P2P foram alteradas.");
        Engine.ConfigureFolder(ReceiptFolderId(session, recipient), folder, "Mod Loader install status", !host, remote);
    }

    void RestoreSession(P2PSession session,bool skipPayload) {
        session.DecisionDevice=null;
        if(session.Sender&&session.Discarded&&!session.AwaitingCancelReceipt)return;
        if(session.Lifecycle&&session.Sender) {
            foreach(var recipient in session.Recipients.Where(peer=>!peer.ReceiptClosed)) {
                // A previous receiving session may already have restored the
                // routes for this friend. Keep them when resuming a send.
                Engine.EnsurePeer(recipient.Device);
                ConfigureReceipt(session,recipient.Device,true);
                if(session.CompareBeforePack&&!session.Completed)
                    TryHostDecisionIo(()=>ConfigureHostDecision(session,recipient.Device,true));
            }
            if(!session.Completed&&!session.Discarded&&!skipPayload)ConfigureOutgoing(session);
            return;
        }
        if(session.Peer!=null)Engine.ConfigurePeerWithRelay(session.Peer,session.ReceiptClosed?null:session.RelayDevice);
        if(session.Lifecycle&&!session.Sender&&!session.ReceiptClosed)ConfigureReceipt(session,session.Peer,false);
        if(!session.Sender)ReceiveHostDecision(session);
        if(skipPayload||session.Discarded||session.Mode=="installed-zip"&&session.Completed&&(session.Sender||session.Lifecycle||!Directory.Exists(Folder(session))))return;
        Engine.ConfigureSharedFolder(session.Id,Folder(session),session.Sender?session.Name:ReceiveLabel(session),
            session.Sender,session.Peer==null?new string[0]:new[]{session.Peer},!session.Completed&&(session.Paused||session.Held||session.RecoveryPending));
    }

    void ConfigureOutgoing(P2PSession session) {
        Engine.ConfigureSharedFolder(session.Id,Folder(session),session.Name,true,
            session.Recipients.Where(peer=>!Terminal(peer.Phase)).Select(peer=>peer.Device),session.Paused);
    }

    void AddRecipient(P2PSession session,string device) {
        Engine.EnsurePeer(device);
        ConfigureReceipt(session,device,true);
        var previous=session.Recipients;
        session.Recipients=previous.Concat(new[]{new P2PRecipient{Device=device}}).ToArray();
        try{
            Save();
            if(session.CompareBeforePack)PublishHostDecision(session,device,HostApproved);
            ConfigureOutgoing(session);
        }
        catch{
            session.Recipients=previous;
            Save();
            throw;
        }
    }

    static bool Terminal(string phase) { return phase=="installed"||phase=="discarded"; }

    static bool AllRecipientsFinished(P2PSession session) {
        var peers=session.Recipients;
        if(!session.Lifecycle||!session.Sender||peers.Length==0)return false;
        foreach(var peer in peers)if(!Terminal(peer.Phase))return false;
        return true;
    }

    string NoticeTag(P2PSession session,string recipient,string phase,string hash) {
        return ReadyTag(session.Hash,session.Id+"\ninstall-status\n"+recipient+"\n"+phase,hash,0);
    }

    string InstallProgressTag(P2PSession session,string recipient,InstallNotice notice) {
        string purpose=notice.Phase=="comparing"?"comparison-progress":"install-progress";
        string context=session.Id+"\n"+purpose+"\n"+recipient+"\n"+(notice.Writing?"write":"verify")+"\n"+notice.Done.ToString(CultureInfo.InvariantCulture);
        return ReadyTag(session.Hash,context,notice.Hash,notice.Total);
    }

    static bool SameNoticeTag(string expected,string tag) {
        if(!P2PPack.HashValid(tag))return false;
        int different=0;
        for(int i=0;i<expected.Length;i++)different|=expected[i]^tag[i];
        return different==0;
    }

    bool PublishNotice(P2PSession session) {
        if(!session.Lifecycle||session.ReceiptClosed||disposed||!Engine.Running)return false;
        string directory=NoticeDirectory(session,Engine.Device);
        string path=Safe.In(directory,"status.json");
        string hash=session.PayloadHash??EmptyHash;
        string phase=session.Phase;
        if(phase==null&&session.CompareBeforePack){
            phase=HasSyncChoice(session)?"choice_sent":session.Error!=null?"choice_failed":session.SyncMode!=0?"comparing":"choosing";
        }
        if(phase==null)return false;
        // Keep phase changes immediate and let the peer fetch a stable progress file between samples.
        DateTime now=DateTime.UtcNow;
        if((phase=="installing"||phase=="comparing")&&session.LastPublishedNoticePhase==phase&&now<session.NextProgressNoticeUtc)return true;
        var notice=new InstallNotice{Phase=phase,Hash=hash,Tag=NoticeTag(session,Engine.Device,phase,hash),
            GeneratedConfigTag=GeneratedConfigTag(session,Engine.Device),ConfigPreviewTag=ConfigPreviewTag(session,Engine.Device),
            ModsOnlyTag=ModsOnlyTag(session,Engine.Device)};
        if(phase=="installed"&&session.ModsOnly&&session.ReceiverSkippedCount>0){
            notice.LocalSkipped=session.ReceiverSkippedCount;
            notice.LocalSkippedTag=SkippedTag(session,Engine.Device,notice);
        }
        var progress=session.InstallProgress;
        if(session.Phase=="installing"&&progress!=null&&progress.Total>0){
            notice.Writing=progress.Writing;
            notice.Done=progress.Done;
            notice.Total=progress.Total;
            notice.ProgressTag=InstallProgressTag(session,Engine.Device,notice);
        }else if(phase=="comparing"){
            var comparison=session.SyncProgress;
            if(comparison!=null&&ValidHostScan(comparison.Done,comparison.Total)){
                notice.Done=comparison.Done;
                notice.Total=comparison.Total;
                notice.ProgressTag=InstallProgressTag(session,Engine.Device,notice);
            }
        }
        string json=Safe.Json.Serialize(notice);
        if(ReadNoticeText(path)==json)return true;
        if(!Safe.TryWriteSharedJson(path,notice))return false;
        Engine.Request("POST","db/scan?folder="+ReceiptFolderId(session,Engine.Device)+"&sub=status.json",null);
        session.LastPublishedNoticePhase=phase;
        session.NextProgressNoticeUtc=now.AddSeconds(phase=="comparing"?1:3);
        return true;
    }

    string GeneratedConfigTag(P2PSession session,string device){
        return ReadyTag(session.Hash,session.Id+"\n"+device+"\ngenerated-configs-v1",EmptyHash,0);
    }

    string ConfigPreviewTag(P2PSession session,string device){
        return ReadyTag(session.Hash,session.Id+"\n"+device+"\nhost-config-preview-v2",EmptyHash,0);
    }

    string SkippedTag(P2PSession session,string device,InstallNotice notice){
        return ReadyTag(session.Hash,session.Id+"\ninstalled-skipped\n"+device,notice.Hash,notice.LocalSkipped);
    }

    string ModsOnlyTag(P2PSession session,string device){
        return ReadyTag(session.Hash,session.Id+"\n"+device+"\nmods-only-v1",EmptyHash,0);
    }

    static string ReadNoticeText(string path){
        try{
            using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete)){
                if(stream.Length>2048)return null;
                using(var reader=new StreamReader(stream))return reader.ReadToEnd();
            }
        }catch(FileNotFoundException){return null;}
        catch(DirectoryNotFoundException){return null;}
        catch(IOException ex){
            int code=ex.HResult&65535;
            if(code==32||code==33)return null;
            throw;
        }
    }

    InstallNotice ReadNotice(P2PSession session,P2PRecipient recipient) {
        string path=Safe.In(NoticeDirectory(session,recipient.Device),"status.json");
        string json=ReadNoticeText(path);
        if(json==null)return null;
        InstallNotice notice;
        try{notice=Safe.Json.Deserialize<InstallNotice>(json);}
        catch(ArgumentException){return null;}
        if(notice==null||!P2PPack.HashValid(notice.Hash)||!P2PPack.HashValid(notice.Tag))return null;
        if(ChoiceNotice(notice.Phase)){
            if(!session.CompareBeforePack||session.PayloadHash!=null||notice.Hash!=EmptyHash)return null;
        }else if(!NoticePhases.Contains(notice.Phase)||notice.Hash!=session.PayloadHash&&(notice.Phase!="discarded"||notice.Hash!=EmptyHash))return null;
        if(!SameNoticeTag(NoticeTag(session,recipient.Device,notice.Phase,notice.Hash),notice.Tag))return null;
        recipient.SupportsGeneratedConfigs=SameNoticeTag(GeneratedConfigTag(session,recipient.Device),notice.GeneratedConfigTag);
        recipient.SupportsModsOnly=SameNoticeTag(ModsOnlyTag(session,recipient.Device),notice.ModsOnlyTag);
        recipient.SupportsConfigPreview=SameNoticeTag(ConfigPreviewTag(session,recipient.Device),notice.ConfigPreviewTag);
        return notice;
    }

    void FinishOutgoingReceipts(P2PSession session){
        foreach(var recipient in session.Recipients){
            if(!recipient.ReceiptClosed){
                var completion=Engine.Get("db/completion?folder="+ReceiptFolderId(session,recipient.Device)+"&device="+recipient.Device);
                if(completion==null||!completion.ContainsKey("remoteState")||Convert.ToString(completion["remoteState"])!="notSharing")continue;
                // The engine may already have detached the folder when deletion
                // fails. Never wait for a second remote state from a missing folder.
                recipient.ReceiptClosed=true;
                Save();
            }
            CloseReceipt(session,recipient.Device);
        }
    }

    void ProcessOutgoing(P2PSession session) {
        if(session.Completed){
            TryCleanupCompletedTransfer(session);
            FinishOutgoingReceipts(session);
            return;
        }
        foreach(var recipient in session.Recipients){
            if(Terminal(recipient.Phase))continue;
            var notice=ReadNotice(session,recipient);
            if(notice==null)continue;
            if(ChoiceNotice(notice.Phase)){
                if(recipient.SyncChoicePhase!=notice.Phase)
                    OnlineDiagnostics.Record("p2p.choice.observed",null,"Estado da escolha recebido.",
                        new{Id=DiagnosticId(session.Id),Phase=notice.Phase});
                recipient.ComparisonProgress=notice.Phase=="comparing"&&!notice.Writing&&
                    ValidHostScan(notice.Done,notice.Total)&&SameNoticeTag(InstallProgressTag(session,recipient.Device,notice),notice.ProgressTag)
                    ?new P2PSyncProgress{Done=notice.Done,Total=notice.Total}:null;
                recipient.SyncChoicePhase=notice.Phase;
                continue;
            }
            recipient.ComparisonProgress=null;
            recipient.SyncChoicePhase=null;
            recipient.InstallProgress=notice.Phase=="installing"&&notice.Total>0&&notice.Total<=InstalledSnapshot.MaxFiles&&
                notice.Done>=0&&notice.Done<=notice.Total&&SameNoticeTag(InstallProgressTag(session,recipient.Device,notice),notice.ProgressTag)
                ?new P2PInstallProgress(notice.Writing,notice.Done,notice.Total,null):null;
            if(recipient.Phase!=notice.Phase){
                if(session.ModsOnly&&notice.Phase=="installed"&&notice.LocalSkipped>0&&notice.LocalSkipped<=1000&&
                    SameNoticeTag(SkippedTag(session,recipient.Device,notice),notice.LocalSkippedTag))
                    session.ReceiverSkippedCount=notice.LocalSkipped;
                recipient.Phase=notice.Phase;
                Save();
                if(notice.Phase=="installed")Notify(true);
            }
        }
        if(AllRecipientsFinished(session)){
            // The receipt is durable before the shared ZIP is removed.
            if(session.Stage!=null)return;
            session.Completed=true;Save();
            TryCleanupCompletedTransfer(session);
            return;
        }
        StartDeferredPreparation(session,()=>session.Recipients.Any(peer=>!Terminal(peer.Phase)&&RecipientReady(session,peer.Device)));
    }

    void StartDeferredPreparation(P2PSession session,Func<bool> ready){
        if(session.Discarded)return;
        if(DeferredPrepared(session)){
            // The ZIP and the host notice travel in independent folders. Retry the final notice
            // if the first publication raced a transport reader or the host restarted after packing.
            if(session.CompareBeforePack&&session.Recipients.Length==1)
                PublishHostDecision(session,session.Recipients[0].Device,HostPreparing,
                    new P2PSyncProgress{Done=100,Total=100,Packing=true});
            return;
        }
        var source=session.OfferSource;
        var state=source??preparationState;
        bool choiceReceived=session.CompareBeforePack&&HasSyncChoice(session);
        if(session.CompareBeforePack&&session.Recipients.Length!=0){
            var recipient=session.Recipients[0];
            string phase=session.Error!=null?HostPreparationFailed:session.Paused?HostPreparationPaused:
                state==null||installedCatalog==null||installedData==null?HostSourceUnavailable:
                choiceReceived?(session.Stage!=null?HostPreparing:null):HostApproved;
            var scan=session.SyncProgress;
            long total=System.Threading.Interlocked.Read(ref session.PreparationTotal);
            if(phase==HostPreparing&&scan==null&&total>0){
                long bytes=System.Threading.Interlocked.Read(ref session.PreparationBytes);
                scan=new P2PSyncProgress{Done=(int)Math.Min(100,bytes*100.0/total),Total=100,Packing=true};
            }
            if(phase!=null)PublishHostDecision(session,recipient.Device,phase,
                (phase==HostApproved||phase==HostPreparing)&&scan!=null&&ValidHostScan(scan.Done,scan.Total)?scan:null);
        }
        if(session.Paused||session.Stage!=null||session.Error!=null)return;
        if(state==null||installedCatalog==null||installedData==null)return;
        if(!ready()){
            if(choiceReceived)PublishHostDecision(session,session.Recipients[0].Device,HostWaitingForTransfer);
            return;
        }
        if(!String.Equals(session.Destination,state.Destination,StringComparison.OrdinalIgnoreCase)){
            session.Error="A pasta de origem do pacote mudou. Abra o projeto com a pasta original e tente novamente.";
            Save();
            return;
        }
        if(source==null&&session.OfferFingerprint!=null&&session.PayloadHash==null){
            if(OfferFingerprint(state)!=session.OfferFingerprint){
                session.Error=GeneralStyle.T("O projeto mudou desde o convite. Gere um novo convite para enviar a versão atual.",
                    "The project changed since the invitation. Create a new invitation to send the current version.");
                Save();
                return;
            }
            session.OfferSource=state;
        }
        InstalledSnapshotManifest plan=null;
        bool full=false;
        // A restart can leave a verified ZIP (or .part) but no ready descriptor.
        // Mods-only transfers must recover the approved plan even in that window.
        if(session.CompareBeforePack&&(session.PayloadHash==null||session.ModsOnly)&&!TryPrepareSync(session,state,out plan,out full))return;
        session.PreparationBytes=0;session.PreparationTotal=0;
        session.Stage="Preparando pacote…";
        if(session.CompareBeforePack)PublishHostDecision(session,session.Recipients[0].Device,HostPreparing);
        Task.Run(()=>{
            try{PrepareDeferred(session,state,installedCatalog,installedData,true,null,plan,full);}
            catch(Exception ex){session.Stage=null;if(!disposed&&!session.Discarded&&!AllRecipientsFinished(session)){session.Error=ex.Message;Save();}}
        });
    }

    bool RecipientReady(P2PSession session,string device) {
        var completion=Engine.Get("db/completion?folder="+session.Id+"&device="+device);
        return completion!=null&&completion.ContainsKey("remoteState")&&Convert.ToString(completion["remoteState"])=="valid";
    }

    P2PTransferStatus OutgoingStatus(P2PSession session,bool connected) {
        var result=new P2PTransferStatus{Connected=connected};
        var lines=new List<P2PRecipientProgress>();
        int index=0,total=0,measured=0,active=0,remotePaused=0;
        bool awaitingChoice=session.CompareBeforePack&&session.PayloadHash==null&&!HasSyncChoice(session);
        foreach(var recipient in session.Recipients){
            index++;
            string label=GeneralStyle.T("Amigo ","Friend ")+index;
            if(recipient.Phase=="discarded"){
                lines.Add(new P2PRecipientProgress{Caption=label+" · "+PhaseLabel(recipient.Phase),Finished=true});
                continue;
            }
            measured++;
            if(Terminal(recipient.Phase)){
                total+=100;
                lines.Add(new P2PRecipientProgress{Caption=label+" · "+PhaseLabel(recipient.Phase),Percent=100,Finished=true});
                continue;
            }
            int percent=0;
            active++;
            bool paused=session.Paused;
            if(Engine.Running){
                var status=Engine.Get("db/completion?folder="+session.Id+"&device="+recipient.Device);
                if(status!=null&&status.ContainsKey("remoteState")){
                    string remote=Convert.ToString(status["remoteState"]);
                    if(remote=="paused")remotePaused++;
                    paused|=remote=="paused";
                    result.Accepted|=remote=="valid"||remote=="paused";
                    if(session.Size>0&&status.ContainsKey("globalBytes")&&Convert.ToInt64(status["globalBytes"])>=session.Size)
                        percent=(int)Math.Max(0,Math.Min(100,Convert.ToDouble(status["completion"])));
                }
            }
            if(recipient.Phase!=null)percent=100;
            else if(Engine.Running&&session.Size>0&&percent<100){
                long partial=PartialBytes(session,recipient.Device);
                percent=Math.Max(percent,(int)Math.Min(99,partial*100.0/session.Size));
            }
            total+=percent;
            string detail=recipient.Phase!=null?PhaseLabel(recipient.Phase)
                : percent==100?GeneralStyle.T("Aguardando instalação","Waiting for installation")
                : paused?GeneralStyle.T("Pausado","Paused")
                : GeneralStyle.T("Enviando","Sending");
            if(awaitingChoice&&recipient.SyncChoicePhase=="comparing"){
                lines.Add(ComparisonBar(recipient.ComparisonProgress,false));
            }else if(recipient.Phase=="installing"){
                var progress=recipient.InstallProgress;
                lines.Add(new P2PRecipientProgress{
                    Caption=label+" · "+(progress==null?detail:InstallCaption(progress)),
                    Percent=progress==null?0:progress.Done*100/progress.Total,
                    Finished=true,Indeterminate=progress==null
                });
            }else lines.Add(new P2PRecipientProgress{Caption=label+" · "+detail,Percent=percent,Finished=percent==100});
        }
        result.Recipients=lines.ToArray();
        result.RemotePaused=active>0&&remotePaused==active;
        result.Percent=measured==0?0:total/measured;
        return result;
    }

    internal static P2PRecipientProgress ComparisonBar(P2PSyncProgress progress,bool local) {
        bool measured=progress!=null&&progress.Total>0;
        string label=local?GeneralStyle.T("Receptor (você)","Receiver (you)"):GeneralStyle.T("Receptor","Receiver");
        return new P2PRecipientProgress{
            Caption=label+" · "+GeneralStyle.T("Conferindo arquivos","Checking files")+
                (measured?" · "+progress.Done+"/"+progress.Total:""),
            Percent=measured?progress.Done*100/progress.Total:0,
            Indeterminate=!measured,Finished=true
        };
    }

    internal static string InstallCaption(P2PInstallProgress progress) {
        string phase=progress!=null&&progress.Writing
            ?GeneralStyle.T("Instalando arquivos","Installing files")
            :GeneralStyle.T("Verificando pacote","Verifying pack");
        return progress!=null&&progress.Total>0?phase+" · "+progress.Done+"/"+progress.Total:phase;
    }

    internal static string PhaseLabel(string phase) {
        switch(phase){
            case "review":return GeneralStyle.T("Download concluído · aguardando escolha","Download complete · waiting for a choice");
            case "installing":return GeneralStyle.T("Instalando","Installing");
            case "retry":return GeneralStyle.T("Download concluído · instalação pendente","Download complete · installation pending");
            case "installed":return GeneralStyle.T("Instalado","Installed");
            case "discarded":return GeneralStyle.T("Recebimento descartado","Download discarded");
            default:return "";
        }
    }

    void CloseReceipt(P2PSession session,string recipient) {
        string folder=NoticeDirectory(session,recipient);
        if(!Directory.Exists(folder))return;
        Engine.RemoveFolder(ReceiptFolderId(session,recipient));
        P2PPack.DeleteSnapshot(folder,0);
    }

    void FinishIncoming(P2PSession session) {
        TryCleanupCompletedTransfer(session);
        if(!session.ReceiptClosed&&!PublishNotice(session))return;
        string directory=NoticeDirectory(session,Engine.Device);
        if(session.ReceiptClosed){
            if(Directory.Exists(directory))CloseReceipt(session,Engine.Device);
            return;
        }
        string id=ReceiptFolderId(session,Engine.Device);
        var remote=Engine.Get("db/completion?folder="+id+"&device="+session.Peer);
        string path=Safe.In(directory,"status.json");
        if(remote==null||!remote.ContainsKey("remoteState")||Convert.ToString(remote["remoteState"])!="valid"
            ||!File.Exists(path)||Convert.ToInt64(remote["globalBytes"])<new FileInfo(path).Length
            ||Convert.ToDouble(remote["completion"])<100||Convert.ToInt64(remote["needBytes"])!=0)return;
        session.ReceiptClosed=true;Save();
        CloseReceipt(session,Engine.Device);
    }

    void SetPhase(P2PSession session,string phase) {
        lock(session){
            if(session.Phase!=phase)OnlineDiagnostics.Record("p2p.phase",null,"A transferência mudou de etapa.",
                new{Id=DiagnosticId(session.Id),Phase=phase,Mode=session.Mode});
            session.Phase=phase;Save();
            try{PublishNotice(session);}
            catch(System.Net.WebException){/* The next pass advertises the durable state. */}
            catch(IOException){/* The receipt may still be indexed by the transport. */}
            catch(UnauthorizedAccessException){/* The next pass retries publication. */}
        }
    }

    void StartInstall(P2PSession session,string zip) {
        if(Interlocked.CompareExchange(ref installing,1,0)!=0)return;
        session.Stage="Conferindo e instalando…";
        var download=session.DownloadWatch;
        session.DownloadWatch=null;
        OnlineDiagnostics.Record("p2p.download.ready",null,"Pacote disponível para instalação.",
            new{Id=DiagnosticId(session.Id),Bytes=session.Size,ObservedMilliseconds=download==null?(long?)null:download.ElapsedMilliseconds});
        Task.Run(()=>{
            var elapsed=Stopwatch.StartNew();
            try{
                Action checkpoint=()=>{if(disposed||session.HostStopped)throw new OperationCanceledException();};
                checkpoint();
                session.InstallProgress=null;
                if(session.Phase==null)Notify(true);
                SetPhase(session,"installing");
                var installer=new InstalledSnapshotInstaller(session.Destination,installedData,installedCatalog,installedFixture);
                var options=session.ReceiveOptions;
                var chooseUpdates=ChooseUpdates;
                var exactPreview=options!=null&&options.Exact?ReadExactPreview(session):null;
                var modsOnlyPreview=session.ModsOnly?ReadModsOnlyPreview(session):null;
                session.ReceiptId=installer.Install(zip,session.Deferred?session.PayloadHash:session.Hash,message=>session.Stage=message,-1,difference=>{
                    if(options!=null)return options.Replace(difference);
                    SetPhase(session,"review");
                    var choice=ChooseVersion;
                    bool replace=choice!=null&&choice(difference);
                    checkpoint();
                    if(replace||difference.SkipSelected)SetPhase(session,"installing");
                    return replace;
                },id=>{session.TransactionId=id;Save();},checkpoint,value=>session.InstallProgress=value,allowReuse:AllowsLocalReuse(session),approveUserFolders:folders=>{
                    if(options!=null)return options.AllowsFolders(folders);
                    SetPhase(session,"review");
                    bool allowed=ApproveUserFolders!=null&&ApproveUserFolders(folders);
                    checkpoint();
                    SetPhase(session,"installing");
                    return allowed;
                },chooseUpdates:options!=null?(Func<int,bool?>)(count=>options.UpdateBackup()):chooseUpdates==null?(Func<int,bool?>)null:count=>{
                    SetPhase(session,"review");
                    bool? backup=chooseUpdates(count);
                    checkpoint();SetPhase(session,"installing");
                    return backup;
                },requireExact:options!=null&&options.Exact,exactCleanup:session.SyncCleanup,
                    exactPreview:exactPreview,modsOnlyPreview:modsOnlyPreview,receivingP2P:true,
                    approvedGeneratedConfigs:exactPreview!=null?ApprovedGeneratedConfigs(exactPreview):ReadApprovedGeneratedConfigs(session),
                    syncBackup:options!=null?(bool?)options.BackupUpdates:null,previousTransaction:session.TransactionId);
                session.SyncBackupAvailable=installer.HasSyncBackup(session.ReceiptId);
                if(session.SyncBackupAvailable){
                    foreach(var previous in SnapshotSessions().Where(s=>s!=session&&s.SyncBackupAvailable&&
                        s.ReceiptId!=null&&String.Equals(s.Destination,session.Destination,StringComparison.OrdinalIgnoreCase)))
                        previous.SyncBackupAvailable=installer.HasSyncBackup(previous.ReceiptId);
                }
                var manifest=installer.ReadManifest(session.ReceiptId);
                var skipped=session.ModsOnly?installer.ReadLocalUnavailable(session.ReceiptId):installer.ReadSkippedDestinations(session.ReceiptId);
                if(skipped.Length==0)
                    ApplyApprovedSyncCleanup(session,manifest);
                else session.SyncCleanup=null;
                VerifyReceivedFiles(session,manifest,checkpoint,skipped);
                if(session.ModsOnly){
                    session.ReceiverSkippedCount=skipped.Length;
                    var ids=new HashSet<string>(manifest.UnverifiedMods??new string[0],StringComparer.Ordinal);
                    ids.UnionWith(skipped);
                    session.SkippedVerificationMods=ids.ToArray();
                    session.SkippedModNames=(manifest.Project??manifest.List).Mods.Where(mod=>ids.Contains(mod.Id)).Select(mod=>mod.Name).ToArray();
                }
                RecordRemainingNightCoopExtras(session,manifest,checkpoint);
                session.ModsOutsidePack=InstalledSnapshot.CountOutsidePack(manifest);
                session.ReceivedGeneratedConfigs=manifest.Files.Where(file=>file.Generated).Select(file=>file.Path).ToArray();
                if(!session.ModsOnly&&session.ModsOutsidePack>0)ReportDiagnosticFailure(session,"mods_outside_pack",null);
                OnlineDiagnostics.Record("p2p.install.files",null,"Arquivos do pacote instalados.",
                    new{Id=DiagnosticId(session.Id),Milliseconds=elapsed.ElapsedMilliseconds});
                var review=ReviewReceived;
                if(review!=null){
                    session.NexusReviewing=true;
                    var project=manifest.Project??manifest.List;
                    long started=elapsed.ElapsedMilliseconds;
                    try{review(project);session.ReviewedProject=project;}
                    catch(Exception ex){OnlineDiagnostics.Record("p2p.nexus.review",null,ex.GetType().Name);}
                    finally{
                        session.NexusReviewing=false;
                        OnlineDiagnostics.Record("p2p.install.nexus",null,"Consulta ao Nexus concluída.",
                            new{Id=DiagnosticId(session.Id),Milliseconds=elapsed.ElapsedMilliseconds-started});
                    }
                }
                session.Completed=true;
                session.Error=null;
                if(session.ModsOnly&&RegisterProject!=null)Save();
                else SetPhase(session,"installed");
                Notify(true);
                var handler=SnapshotInstalled;
                if(handler!=null)handler(session);
            }catch(OperationCanceledException){/* The transport and any committed installation journal are kept. */}
            catch(Exception ex){
                if(!disposed){
                    OnlineDiagnostics.Failure("p2p.install.failed",ex,"Instalar e verificar o pacote recebido.",stage:session.Phase);
                    ReportDiagnosticFailure(session,"install_failed",ex);
                    session.Error=ex.Message;
                    SetPhase(session,"retry");
                    Notify();
                }
            }finally{
                session.Stage=null;
                Interlocked.Exchange(ref installing,0);
                // Publish a committed project promptly, without polling idle connections more often.
                var timer=pump;
                if(session.Completed&&session.ModsOnly&&RegisterProject!=null&&timer!=null&&!disposed){
                    try{timer.Change(1,1000);}catch(ObjectDisposedException){}
                }
                TryCleanupCompletedTransfer(session);
            }
        });
    }

    internal void PublishProject(P2PSession session,bool retry=false){
        lock(session){
            if(RegisterProject==null||!session.Completed||session.Sender||session.ListImported||session.ReceiptId==null||
                session.ProjectError!=null&&!retry)return;
            try{
                if(!RegisterProject(session))return;
                session.ListImported=true;
                session.ProjectError=null;
            }catch(Exception ex){
                session.ProjectError=GeneralStyle.T("Mods instalados. Não foi possível salvar o projeto: ","Mods installed. Could not save the project: ")+ex.Message;
                ReportDiagnosticFailure(session,"project_save_failed",ex);
            }
            Save();
        }
    }

    internal void PreserveInterrupted(P2PSession session) {
        lock(session){
            if(session.Completed||session.Discarded)return;
            session.Held=true;
            session.RecoveryPending=false;
            if(Engine.Running)Engine.Pause(session.Id,true);
            Save();
        }
    }

    internal void DiscardIncoming(P2PSession session) {
        lock(session){
            if(session.Sender||session.Completed||session.Stage!=null)
                throw new IOException("Selecione um recebimento interrompido.");
            if(session.Discarded)return;
            PreserveInterrupted(session);
            string zip=Safe.In(Folder(session),"pack.zip");
            string expectedHash=session.Deferred?session.PayloadHash:session.Hash;
            if(session.TransactionId!=null||(!session.Lifecycle&&expectedHash!=null&&File.Exists(zip))){
                var installer=new InstalledSnapshotInstaller(session.Destination,installedData,installedCatalog,installedFixture);
                string installed=installer.DiscardInterrupted(session.TransactionId,zip,expectedHash);
                if(installed!=null)session.ReceiptId=installed;
                if(installed!=null&&!session.ModsOnly&&(session.ReceiveOptions==null||!session.ReceiveOptions.Exact)&&
                    !installer.ReadManifest(installed).RequiresMirror){
                    session.Completed=true;
                    session.Error=null;
                    SetPhase(session,"installed");
                    return;
                }
                // A committed transaction is not rolled back by discarding the download.
                // Preserve its project and backup, but never signal verified parity to the host.
                if(installed!=null&&!session.ListImported&&RegisterProject!=null){
                    session.SyncBackupAvailable=installer.HasSyncBackup(installed);
                    if(!RegisterProject(session))throw new IOException(GeneralStyle.T(
                        "Os mods já foram instalados. Salve o projeto antes de descartar o download.",
                        "Mods have been installed. Save the project before discarding the download."));
                    session.ListImported=true;
                    Save();
                }
            }
            session.Discarded=true;
            session.AutoInstall=false;
            session.Error=null;
            SetPhase(session,"discarded");
            TryCleanupCompletedTransfer(session);
        }
    }

    internal void RetryPreparation(P2PSession session) {
        lock(session){
            if(!session.Sender||session.Stage!=null||session.Completed||session.Discarded)return;
            session.Error=null;
            Save();
        }
    }
}
