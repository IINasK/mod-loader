using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

internal sealed partial class P2PService {
    internal static string AcceptanceProof(string key,string folder,string device,bool lifecycle=false){
        if(!P2PPack.HashValid(key)||!P2PInvite.DeviceValid(device))throw new IOException("Aceitação inválida.");
        var bytes=new byte[32];for(int i=0;i<bytes.Length;i++)bytes[i]=Convert.ToByte(key.Substring(i*2,2),16);
        using(var mac=new HMACSHA256(bytes))return "MLA1|"+folder+"|"+Safe.Hex(mac.ComputeHash(Encoding.UTF8.GetBytes((lifecycle?"mod-loader-accept-2\n":"mod-loader-accept-1\n")+folder+"\n"+device)));
    }
    internal static bool AcceptanceMatches(string proof,string key,string folder,string device,bool lifecycle=false){
        if(!P2PInvite.DeviceValid(device)||proof==null||!proof.StartsWith("MLA1|"+folder+"|",StringComparison.Ordinal))return false;
        string expected=AcceptanceProof(key,folder,device,lifecycle);if(proof.Length!=expected.Length)return false;
        int different=0;for(int i=0;i<proof.Length;i++)different|=proof[i]^expected[i];return different==0;
    }
    string ReceiveLabel(P2PSession s){return s.Automatic?AcceptanceProof(s.Hash,s.Id,Engine.Device,s.Lifecycle):s.Name;}
    void AdvertiseAcceptance(P2PSession s){
        if(!s.Automatic)return;
        lock(startGate)Engine.Request("PATCH","config/devices/"+Engine.Device,new{name=ReceiveLabel(s)});
    }
    void RefreshAcceptance(P2PSession s){
        // Pausing a device affects both directions, including lifecycle sends
        // whose peer is recorded only in Recipients.
        if(SnapshotSessions().Any(other=>other!=s&&!other.Completed&&!other.Discarded&&!other.Held&&!other.Paused&&
            (other.Peer==s.Peer||other.Recipients.Any(peer=>peer.Device==s.Peer&&!Terminal(peer.Phase)))))return;
        lock(startGate){
            var device=Engine.Get("config/devices/"+s.Peer);if(device.ContainsKey("paused")&&Convert.ToBoolean(device["paused"]))return;
            // Re-advertise the upgraded proof; the peer's pending-folder cache may still hold the previous label.
            Engine.Request("PATCH","config/devices/"+s.Peer,new{paused=true});
            try{
                var watch=System.Diagnostics.Stopwatch.StartNew();
                while(watch.ElapsedMilliseconds<5000){var connections=Engine.Get("system/connections")["connections"] as Dictionary<string,object>;object raw;if(connections==null||!connections.TryGetValue(s.Peer,out raw)||!Convert.ToBoolean(((Dictionary<string,object>)raw)["connected"]))break;System.Threading.Thread.Sleep(50);}
            }finally{Engine.Request("PATCH","config/devices/"+s.Peer,new{paused=false});}
        }
    }
    void RestoreAcceptanceName(){var pending=SnapshotSessions().LastOrDefault(s=>!s.Sender&&s.Automatic&&!s.Completed&&!s.Discarded);if(pending!=null)AdvertiseAcceptance(pending);}
    internal bool UpgradeInvitation(P2PSession s){
        lock(s)lock(startGate){if(!s.Sender||!s.Deferred||s.Automatic||s.Completed||s.Discarded||s.Peer!=null)return false;s.Automatic=true;Save();return true;}
    }
    readonly Dictionary<P2PSession,Dictionary<string,Task<bool>>> connectionDecisions=
        new Dictionary<P2PSession,Dictionary<string,Task<bool>>>();

    const string HostDecisionFile="host-decision.json";
    const string HostCanceled="host_canceled";
    internal const string HostWaiting="waiting_for_host_choice",HostApproved="host_approved",HostDeclined="host_declined";

    internal const string HostPreparing="host_preparing",HostPreparationFailed="host_preparation_failed",
        HostSourceUnavailable="host_source_unavailable",HostPreparationPaused="host_preparation_paused",
        HostWaitingForTransfer="host_waiting_for_transfer";

    internal static bool HostAcknowledgedChoice(string phase){
        return phase==HostPreparing||phase==HostPreparationFailed||phase==HostSourceUnavailable||phase==HostPreparationPaused||
            phase==HostWaitingForTransfer;
    }

    string HostDecisionRoot(P2PSession session){
        return Safe.In(Root,"connection-status/"+session.Id);
    }
    string HostDecisionFolder(P2PSession session,string receiver){
        string id="ml-"+InstalledSnapshot.Hash(Encoding.UTF8.GetBytes("host-decision\n"+session.Id+"\n"+receiver)).Substring(0,32);
        return Safe.In(HostDecisionRoot(session),id);
    }
    void ConfigureHostDecision(P2PSession session,string remote,bool host){
        string folder=HostDecisionFolder(session,host?remote:Engine.Device);
        Safe.NoLinks(folder);
        Directory.CreateDirectory(folder);
        string ignore=Safe.In(folder,".stignore"),rules="!"+HostDecisionFile+"\n*\n";
        Safe.NoLinks(ignore);
        if(!File.Exists(ignore))File.WriteAllText(ignore,rules);
        else if(new FileInfo(ignore).Length>128||File.ReadAllText(ignore)!=rules)
            throw new IOException("As regras da pasta de aprovação P2P foram alteradas.");
        Engine.ConfigureFolder(Path.GetFileName(folder),folder,"Mod Loader connection status",host,remote);
        session.DecisionDevice=remote;
    }
    void ReceiveHostDecision(P2PSession session){
        if(session.CompareBeforePack&&!session.Completed&&!session.Discarded)
            TryHostDecisionIo(()=>ConfigureHostDecision(session,session.Peer,false));
    }
    static bool ValidHostScan(int done,int total){
        return total>0&&total<=InstalledSnapshot.MaxFiles&&done>=0&&done<=total;
    }

    static string HostScanTag(P2PSession session,string receiver,string phaseTag,int done,int total,bool packing){
        var counts=Encoding.UTF8.GetBytes(done.ToString(CultureInfo.InvariantCulture)+"/"+total.ToString(CultureInfo.InvariantCulture)+(packing?"/pack":"/scan"));
        return ReadyTag(session.Hash,session.Id+"\n"+receiver+"\nhost-scan\n"+phaseTag,InstalledSnapshot.Hash(counts),counts.Length);
    }

    void PublishHostDecision(P2PSession session,string receiver,string phase,P2PSyncProgress progress=null){
        if(session.Discarded&&phase!=HostCanceled)return;
        TryHostDecisionIo(()=>{
            string folder=HostDecisionFolder(session,receiver);
            string path=Safe.In(folder,HostDecisionFile);
            Safe.NoLinks(path);
            if(session.DecisionDevice!=receiver||!File.Exists(path)){
                Engine.EnsurePeer(receiver);
                ConfigureHostDecision(session,receiver,true);
            }
            if(File.Exists(path)){
                P2PSyncProgress previous;
                if(ReadHostDecision(session,receiver,out previous)==phase&&
                    (progress==null?previous==null:previous!=null&&progress.Done==previous.Done&&progress.Total==previous.Total&&progress.Packing==previous.Packing))return;
            }
            WriteSyncMessage(session,receiver,path,HostDecisionFile,phase,progress);
            ScanSyncFolder(Path.GetFileName(folder));
        });
    }
    string ReadHostDecision(P2PSession session,string receiver){
        P2PSyncProgress progress;
        return ReadHostDecision(session,receiver,out progress);
    }
    internal bool HasCancelNotice(P2PSession session,string receiver){
        return ReadHostDecision(session,receiver)==HostCanceled;
    }
    string ReadHostDecision(P2PSession session,string receiver,out P2PSyncProgress progress){
        progress=null;
        if(!session.CompareBeforePack||receiver==null)return null;
        string phase=null;
        P2PSyncProgress verified=null;
        TryHostDecisionIo(()=>{
            string path=Safe.In(HostDecisionFolder(session,receiver),HostDecisionFile);
            Safe.NoLinks(path);
            if(!File.Exists(path))return;
            string hash;
            SyncMessage envelope=null;
            string value=Safe.Json.Deserialize<string>(ReadSyncMessage(session,receiver,path,HostDecisionFile,out hash,1024,item=>envelope=item));
            if((value==HostApproved&&!envelope.Packing||value==HostPreparing)&&ValidHostScan(envelope.Done,envelope.Total)&&
                (!envelope.Packing||envelope.Total==100)&&
                SameNoticeTag(HostScanTag(session,receiver,envelope.Tag,envelope.Done,envelope.Total,envelope.Packing),envelope.ProgressTag))
                verified=new P2PSyncProgress{Done=envelope.Done,Total=envelope.Total,Packing=envelope.Packing};
            if(value==HostWaiting||value==HostApproved||value==HostDeclined||value==HostCanceled||HostAcknowledgedChoice(value))phase=value;
        });
        progress=verified;
        return phase;
    }
    void CloseHostDecision(P2PSession session){
        if(!session.CompareBeforePack)return;
        string root=HostDecisionRoot(session);
        Safe.NoLinks(root);
        if(!Directory.Exists(root))return;
        foreach(var folder in Directory.GetDirectories(root).Where(path=>Regex.IsMatch(Path.GetFileName(path),@"\Aml-[a-f0-9]{32}\z"))){
            Safe.NoLinks(folder);
            if(Engine.Running)Engine.RemoveFolder(Path.GetFileName(folder));
            P2PPack.DeleteSnapshot(folder,0);
        }
        if(!Directory.EnumerateFileSystemEntries(root).Any())Directory.Delete(root);
    }
    static void TryHostDecisionIo(Action action){
        try{action();}
        catch(Exception ex){
            if(!(ex is WebException||ex is IOException||ex is UnauthorizedAccessException||ex is ArgumentException||ex is InvalidOperationException))throw;
            OnlineDiagnostics.Record("p2p.approval.status",null,ex.GetType().Name);
        }
    }

    volatile string unmatchedInvitationId;
    internal string UnmatchedInvitationId {get{return unmatchedInvitationId;}}

    void DetectUnmatchedInvitation(Dictionary<string,object> folders,HashSet<string> verifiedPeers){
        var recognized=new HashSet<string>(SnapshotSessions().Where(s=>!s.Discarded).Select(s=>s.Id),StringComparer.Ordinal);
        DateTimeOffset newest=DateTimeOffset.UtcNow.AddMinutes(-2);
        string mismatch=null;
        foreach(var entry in folders){
            if(recognized.Contains(entry.Key)||!Regex.IsMatch(entry.Key,@"\Aml-[a-f0-9]{32}\z"))continue;
            var folder=entry.Value as Dictionary<string,object>;
            object raw;
            var peers=folder!=null&&folder.TryGetValue("offeredBy",out raw)?raw as Dictionary<string,object>:null;
            if(peers==null)continue;
            foreach(var peer in peers){
                if(!P2PInvite.DeviceValid(peer.Key)||peer.Key==Engine.Device||verifiedPeers.Contains(peer.Key))continue;
                var details=peer.Value as Dictionary<string,object>;
                object label,time;
                if(details==null||!details.TryGetValue("label",out label)||!details.TryGetValue("time",out time))continue;
                string proof=Convert.ToString(label),prefix="MLA1|"+entry.Key+"|";
                if(!proof.StartsWith(prefix,StringComparison.Ordinal)||!P2PPack.HashValid(proof.Substring(prefix.Length)))continue;
                DateTimeOffset observed;
                if(!DateTimeOffset.TryParse(Convert.ToString(time,CultureInfo.InvariantCulture),CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,out observed)||observed<newest)continue;
                // An unmatched label is only a hint. It never authorizes a device or a share.
                newest=observed;mismatch=DiagnosticId(entry.Key);
            }
        }
        if(mismatch!=null&&mismatch!=unmatchedInvitationId)
            OnlineDiagnostics.Record("p2p.invitation.unmatched",null,"Pedido recebido para um convite ausente neste projeto.",new{Id=mismatch});
        unmatchedInvitationId=mismatch;
    }

    void DetectAcceptances(){
        var waiting=installedSessions.Where(s=>s.Sender&&s.Automatic&&!s.Completed&&!s.Discarded&&(s.Lifecycle?s.Recipients.Length<(s.CompareBeforePack?1:3):s.Peer==null)).ToArray();
        foreach(var session in connectionDecisions.Keys.Where(session=>!waiting.Contains(session)).ToArray())
            connectionDecisions.Remove(session);
        if(waiting.Length==0){unmatchedInvitationId=null;return;}
        foreach(var session in waiting)lock(session){
            Dictionary<string,Task<bool>> decisions;
            if(!connectionDecisions.TryGetValue(session,out decisions))continue;
            // A manually authorized reply may have arrived while the dialog
            // was open. Never publish an older decision over that approval.
            if(session.Completed||session.Discarded||session.Recipients.Length!=0)continue;
            foreach(var item in decisions){
                if(!item.Value.IsCompleted)PublishHostDecision(session,item.Key,HostWaiting);
                else if(item.Value.Status!=TaskStatus.RanToCompletion||!item.Value.Result)
                    PublishHostDecision(session,item.Key,HostDeclined);
            }
            var accepted=decisions.FirstOrDefault(item=>item.Value.Status==TaskStatus.RanToCompletion&&item.Value.Result);
            if(accepted.Key==null){
                if(decisions.Count!=0&&decisions.Values.All(task=>task.IsCompleted))
                    ConnectionDiagnosticPhase(session.Id,"host_declined");
                continue;
            }
            lock(startGate){
                AddRecipient(session,accepted.Key);
                connectionDecisions.Remove(session);
            }
        }
        var devices=Engine.Get("cluster/pending/devices");var folders=Engine.Get("cluster/pending/folders");
        var verifiedPeers=new HashSet<string>(SnapshotSessions().Where(s=>s.Sender&&!s.Completed&&!s.Discarded)
            .SelectMany(s=>s.Recipients.Select(peer=>peer.Device).Concat(s.Peer==null?new string[0]:new[]{s.Peer})),StringComparer.Ordinal);
        foreach(var s in waiting){
            var candidates=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var pair in devices){var details=pair.Value as Dictionary<string,object>;if(details!=null&&details.ContainsKey("name"))candidates[pair.Key]=Convert.ToString(details["name"]);}
            object offered;var folder=folders.TryGetValue(s.Id,out offered)?offered as Dictionary<string,object>:null;
            var peers=folder!=null&&folder.ContainsKey("offeredBy")?folder["offeredBy"] as Dictionary<string,object>:null;
            if(peers!=null)foreach(var pair in peers){var details=pair.Value as Dictionary<string,object>;if(details!=null&&details.ContainsKey("label")){
                string label=Convert.ToString(details["label"]);
                if(AcceptanceMatches(label,s.Hash,s.Id,pair.Key,s.Lifecycle))candidates[pair.Key]=label;
            }}
            foreach(var peer in candidates){
                if(peer.Key==Engine.Device||!AcceptanceMatches(peer.Value,s.Hash,s.Id,peer.Key,s.Lifecycle))continue;
                verifiedPeers.Add(peer.Key);
                lock(s)lock(startGate){
                    if(s.Completed||s.Discarded)break;
                    if(s.Lifecycle){
                        if(s.Recipients.Length>=(s.CompareBeforePack?1:3)||s.Recipients.Any(p=>p.Device==peer.Key))continue;
                        var confirm=ConfirmConnection;
                        if(s.CompareBeforePack&&confirm!=null){
                            Dictionary<string,Task<bool>> decisions;
                            if(!connectionDecisions.TryGetValue(s,out decisions))
                                connectionDecisions[s]=decisions=new Dictionary<string,Task<bool>>(StringComparer.Ordinal);
                            if(decisions.ContainsKey(peer.Key)||decisions.Count>=16||
                                connectionDecisions.Values.Any(group=>group.Values.Any(task=>!task.IsCompleted)))continue;
                            ConnectionDiagnosticPhase(s.Id,"waiting_for_host_choice");
                            decisions.Add(peer.Key,confirm(s));
                            break;
                        }
                        AddRecipient(s,peer.Key);
                        continue;
                    }
                    if(s.Peer!=null)break;
                    // Only possession of this invitation can authorize this exact TLS device; never trust a pending name alone.
                    Authorize(new P2PInvite{Kind="accept",Device=peer.Key,Folder=s.Id,ManifestHash=s.Hash,Name=s.Name,Mode=s.Mode,Deferred=s.Deferred,Automatic=true,Size=0}.Encode());
                    OnlineDiagnostics.Record("p2p.accepted",null,"Convite aceito automaticamente.");
                }
                break;
            }
        }
        DetectUnmatchedInvitation(folders,verifiedPeers);
    }
}
