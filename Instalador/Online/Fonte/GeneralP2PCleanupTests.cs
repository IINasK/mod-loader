using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;

internal static class GeneralP2PCleanupTests {
    const string Device="AAAAAAA-AAAAAAA-AAAAAAA-AAAAAAA-AAAAAAA-AAAAAAA-AAAAAAA-AAAAAAA";
    internal static int Run(string parent) {
        string root=OnlineTests.NestedRoot(parent,"cleanup-");Directory.CreateDirectory(root);
        var checks=new List<string>();Action<bool,string> check=(ok,label)=>{if(!ok)throw new IOException(label);checks.Add(label);};
        try {
            OfflineSenders(root,check);
            InterruptedDiscard(root,check);
            HistoryCapacity(root,check);
            SelectionLimit(root,check);
            IdleHistory(root,check);
            ManifestEquality(check);
            AbandonedPreparation(root,check);
            UnsafeTargets(root,check);
            ReceiverArtifacts(root,check);
            BackupRetention(root,check);
            GameVersions(check);
            GenericRetirement(root,check);
            GenericRetirement(Directory.CreateDirectory(Safe.In(root,"nc")).FullName,check,true);
            BlockedRollback(root,check);
            PrivatePayloads(root,check);
            Safe.WriteJson(Safe.In(root,"resultado-p2p-cleanup.json"),new{Passed=true,Checks=checks,RealGameTouched=false,NetworkUsed=false});
            return checks.Count;
        } catch(Exception ex) {
            Safe.WriteJson(Safe.In(root,"resultado-p2p-cleanup.json"),new{Passed=false,Checks=checks,Error=ex.ToString()});throw;
        }
    }
    static P2PSession Session(bool sender,bool complete,bool lifecycle=false) {
        return new P2PSession{Id="ml-"+Guid.NewGuid().ToString("N"),Name="Fixture",Hash=new string('a',64),Size=16,
            Mode="installed-zip",Sender=sender,Completed=complete,Lifecycle=lifecycle,Peer=sender?null:Device};
    }
    static string Payload(P2PService service,P2PSession session) {
        string folder=service.Folder(session);Directory.CreateDirectory(folder);
        File.WriteAllText(Safe.In(folder,"pack.zip"),"fixture payload");
        File.WriteAllText(Safe.In(folder,"pack.zip.part"),"partial");
        File.WriteAllText(Safe.In(folder,"ready.json"),"fixture metadata");
        Directory.CreateDirectory(Safe.In(folder,".stfolder"));return folder;
    }
    static void Persist(P2PService service){Safe.WriteJson(Safe.In(service.Root,"sessions.json"),service.Sessions);}
    static void IdleHistory(string root,Action<bool,string> check){
        using(var service=new P2PService(Safe.In(root,"idle"),Safe.In(root,"idle-files"),true)){
            var item=Session(true,true);
            item.TransportReleased=true;
            service.Sessions.Add(item);
            string folder=Directory.CreateDirectory(service.Folder(item)).FullName;
            check(!service.NeedsSharingConnection(),"A released directory does not require a network connection.");
            string note=Safe.In(folder,"local.txt");
            File.WriteAllText(note,"local");
            service.CleanupCompletedTransfers();
            check(!service.NeedsSharingConnection()&&File.ReadAllText(note)=="local","An unrelated file stays local and does not restart the engine.");
        }
    }
    static void SelectionLimit(string root,Action<bool,string> check){
        var files=Enumerable.Range(0,FixedInstaller.ExtraResetLimit+1)
            .Select(i=>new OwnedChange{Path="archive/pc/mod/extra"+i+".archive",Before=new string('a',64)}).ToArray();
        var group=new P2PSyncExtra{BackupAllowed=true};
        var comparison=new P2PSyncComparison{Extras=new[]{group,new P2PSyncExtra{BackupAllowed=true,Files=files.Skip(files.Length-1).ToArray()}}};
        foreach(int count in new[]{files.Length-2,files.Length-1}){
            group.Files=files.Take(count).ToArray();
            check(P2PService.SelectedCleanup(comparison,new[]{0}).Count==count,"Accept an eligible selection of "+count+" files.");
        }
        bool rejected=false;
        try{P2PService.SelectedCleanup(comparison,new[]{0,1});}catch(IOException){rejected=true;}
        check(rejected,"Limit applies to files across groups, before committing a choice.");
        var home=Safe.In(root,"limits");
        var store=Safe.In(root,"limit-store");
        var prior=Session(false,false,true);
        prior.Automatic=prior.Deferred=prior.CompareBeforePack=prior.ModsOnly=true;
        prior.Size=0;prior.SyncCleanup=files.ToList();
        var other=Session(true,false);
        using(var service=new P2PService(home,store,true)){
            service.Sessions.AddRange(new[]{prior,other});
            Persist(service);
        }
        using(var service=new P2PService(home,store,true)){
            var restored=service.Sessions.Single(s=>s.Id==prior.Id);
            check(restored.SyncCleanup==null&&restored.Error!=null&&!restored.AutoSyncOnClean&&
                service.Sessions.Any(s=>s.Id==other.Id),"An old rejected selection can be reviewed again without losing another session.");
        }
    }
    static void ManifestEquality(Action<bool,string> check){
        Func<InstalledSnapshotManifest> make=()=>new InstalledSnapshotManifest{
            Project=new GeneralModList{Categories=new List<string>{"A","B"}},
            ManualUpdateMods=new List<string>{"a","b"},ProjectManualUpdateMods=new List<string>{"a","b","c"}
        };
        var left=make();var right=make();
        foreach(string key in new[]{"A","B"})left.Project.CategoryDescriptions.Add(key,key);
        foreach(string key in new[]{"B","A"})right.Project.CategoryDescriptions.Add(key,key);
        right.ManualUpdateMods.Reverse();right.ProjectManualUpdateMods.Reverse();
        P2PService.VerifyExactContents(left,right);
        check(true,"Map insertion order and preference order do not change an approved pack.");
        Action<string> reject=label=>{
            bool failed=false;
            try{P2PService.VerifyExactContents(left,right);}catch(IOException){failed=true;}
            check(failed,label);
        };
        right.Project.Categories.Reverse();reject("Category order still matters.");
        right.Project.Categories.Reverse();right.Project.CategoryDescriptions["A"]="changed";reject("Descriptions still matter.");
        right.Project.CategoryDescriptions["A"]="A";right.ProjectManualUpdateMods.Remove("c");reject("Project preferences still matter.");
        right.ProjectManualUpdateMods.Add("c");right.ManualUpdateMods[0]="a";reject("Duplicated IDs cannot replace another preference.");
    }
    static void HistoryCapacity(string root,Action<bool,string> check){
        string home=Safe.In(root,"history"),store=Safe.In(root,"history-packs");
        var completed=Session(false,true,true);
        completed.ModsOnly=true;
        completed.ReceiptId=Guid.NewGuid().ToString("N");
        var canceled=Session(false,false,true);
        canceled.Discarded=canceled.TransportReleased=canceled.ReceiptClosed=true;
        using(var service=new P2PService(home,store,true)){
            service.Sessions.AddRange(new[]{completed,canceled});
            var partial=Session(false,true,true);
            partial.TransportReleased=partial.ReceiptClosed=partial.InstallArtifactsCleaned=partial.ListImported=partial.ModsOnly=true;
            partial.SkippedModNames=new[]{"Fixture"};
            service.Sessions.Insert(0,partial);
            for(int i=0;i<97;i++){
                var active=Session(true,false,true);
                active.SelectedMods=Enumerable.Range(0,600).Select(n=>"fixture-mod-entry-"+n).ToArray();
                service.Sessions.Add(active);
            }
            service.RegisterProject=session=>false;
            service.DismissCompletedTransfer(completed);
            check(!completed.HistoryDismissed,"A failed project save must remain available for retry.");
            Persist(service);
        }
        using(var service=new P2PService(home,store,true)){
            check(service.SnapshotSessions().Length==100&&service.HasSessionRoom()&&service.SnapshotSessions().Length==99&&
                service.SnapshotSessions().All(s=>s.Id!=canceled.Id),"Reopen a large history and reclaim only a closed, discarded session at capacity.");
        }
    }
    static void InterruptedDiscard(string root,Action<bool,string> check){
        string home=Safe.In(root,"discard-home"),store=Safe.In(root,"discard-data");
        var incoming=Session(false,false,true);
        incoming.ModsOnly=true;
        string folder,other,outgoing;
        using(var service=new P2PService(home,store,true)){
            var keep=Session(false,false,true);
            var canceled=Session(true,false,true);
            service.Sessions.AddRange(new[]{incoming,keep,canceled});
            folder=Payload(service,incoming);
            other=Payload(service,keep);
            outgoing=Payload(service,canceled);
            service.CancelSend(canceled);
            using(File.OpenRead(Safe.In(folder,"pack.zip.part"))){
                service.DiscardIncoming(incoming);
                check(incoming.Discarded&&incoming.CleanupPending&&Directory.Exists(folder),
                    "An open partial file defers cleanup but does not cancel the discard decision.");
            }
        }
        using(var reopened=new P2PService(home,store,true,true)){
            var restored=reopened.SnapshotSessions().Single(s=>s.Id==incoming.Id);
            check(restored.Discarded&&!restored.CleanupPending&&!restored.RecoveryPending&&!Directory.Exists(folder)&&!Directory.Exists(outgoing)&&
                File.Exists(Safe.In(other,"pack.zip.part")),"Restart cleans a previously locked discard and keeps other partial downloads.");
        }
    }

    static void OfflineSenders(string root,Action<bool,string> check) {
        string privateRoot=Safe.In(root,"sender"),store=Safe.In(root,"transfers");
        var done=Session(true,true);done.Paused=true;done.Held=true;
        P2PSession active=Session(true,false),paused=Session(true,false),many=Session(true,false,true),inconsistent=Session(true,true,true);
        paused.Paused=true;paused.Held=true;
        many.Recipients=new[]{new P2PRecipient{Device=Device,Phase="installed"},new P2PRecipient{Device=Device.Replace('A','B'),Phase="retry"}};
        inconsistent.Recipients=new[]{new P2PRecipient{Device=Device,Phase="retry"}};
        var completeMany=Session(true,true,true);
        completeMany.Recipients=new[]{new P2PRecipient{Device=Device,Phase="installed"},new P2PRecipient{Device=Device.Replace('A','B'),Phase="discarded"}};
        string completedPath,activePath,pausedPath,manyPath,inconsistentPath,completeManyPath;
        using(var service=new P2PService(privateRoot,store,true)) {
            service.Sessions.AddRange(new[]{done,active,paused,many,inconsistent,completeMany});
            completedPath=Payload(service,done);activePath=Payload(service,active);pausedPath=Payload(service,paused);
            manyPath=Payload(service,many);inconsistentPath=Payload(service,inconsistent);completeManyPath=Payload(service,completeMany);
            string untracked=Directory.CreateDirectory(Safe.In(store,"unknown")).FullName;File.WriteAllText(Safe.In(untracked,"personal.zip"),"preserve");
            string originals=Directory.CreateDirectory(Safe.In(privateRoot,"received")).FullName;File.WriteAllText(Safe.In(originals,"original.zip"),"preserve legacy source");
            Persist(service);
            string home=Directory.CreateDirectory(Safe.In(privateRoot,"syncthing")).FullName;
            using(var otherOwner=new FileStream(Safe.In(home,"engine.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)) {
                service.CleanupCompletedTransfers();
                check(Directory.Exists(completedPath),"A helper lease held by another instance prevents offline deletion.");
            }
        }
        using(var reopened=new P2PService(privateRoot,store,true)) {
            check(!reopened.Engine.Running&&!Directory.Exists(completedPath),"Reopening removes a completed sender's ZIP, partial ZIP and metadata without starting the helper or using the network.");
            check(!Directory.Exists(completeManyPath),"A completed multi-recipient send is cleaned after every recipient is installed or discarded.");
            check(Directory.Exists(activePath)&&Directory.Exists(pausedPath)&&Directory.Exists(manyPath),"Active, paused, held and partially delivered transfers retain their resume data.");
            check(Directory.Exists(inconsistentPath),"An inconsistent completion flag cannot delete a send whose recipient still requires a retry.");
            check(File.Exists(Safe.In(store,"unknown/personal.zip"))&&File.Exists(Safe.In(privateRoot,"received/original.zip")),"Cleanup preserves unregistered files and private legacy mod sources.");
            var completed=reopened.Sessions.Single(s=>s.Id==done.Id);
            check(completed.TransportReleased&&!completed.CleanupPending,"Successful offline cleanup is persisted independently of pause and hold flags.");
            string locked=Payload(reopened,completed);
            using(var lease=new FileStream(Safe.In(locked,"pack.zip"),FileMode.Open,FileAccess.Read,FileShare.Read)) {
                reopened.CleanupCompletedTransfers();
                check(completed.CleanupPending&&completed.Error==null&&File.Exists(Safe.In(locked,"pack.zip")),"A locked ZIP records a retryable cleanup failure without changing a successful installation into a transfer error.");
            }
            var deadline=DateTime.UtcNow.AddSeconds(12);
            while((Directory.Exists(locked)||completed.CleanupPending)&&DateTime.UtcNow<deadline)System.Threading.Thread.Sleep(40);
            check(!Directory.Exists(locked)&&!completed.CleanupPending&&!reopened.Engine.Running,"A background retry finishes cleanup after releasing the ZIP, without reopening sharing or starting the helper.");
            reopened.CleanupCompletedTransfers();
            check(!Directory.Exists(completedPath),"Repeated cleanup is idempotent and does not recreate a completed transfer directory.");
            Directory.CreateDirectory(completedPath);
            reopened.CleanupCompletedTransfers();
            check(!Directory.Exists(completedPath),"Retry removes an empty session directory even after release.");
            var withPersonal=Payload(reopened,completed);
            string note=Safe.In(withPersonal,"personal.txt");
            File.WriteAllText(note,"preserve");
            reopened.CleanupCompletedTransfers();
            check(File.ReadAllText(note)=="preserve"&&Directory.GetFiles(withPersonal).Length==1,
                "Unknown files inside a completed transport survive removal of the downloaded payload.");
        }
    }
    static void AbandonedPreparation(string root,Action<bool,string> check) {
        using(var service=new P2PService(Safe.In(root,"abandoned"),Safe.In(root,"abandoned-packs"),true)) {
            var send=Session(true,false,true);
            send.Deferred=send.Automatic=true;send.Size=0;
            var first=new P2PRecipient{Device=Device,Phase="discarded"};
            var last=new P2PRecipient{Device=Device.Replace('A','B')};
            send.Recipients=new[]{first,last};
            service.Sessions.Add(send);
            var failures=new[]{new P2PVerificationFailure("fixture","Test","missing")};
            var review=System.Threading.Tasks.Task.Run(()=>{
                try{service.ReviewSnapshotProblems(send,failures,1);return false;}
                catch(OperationCanceledException){return true;}
            });
            check(System.Threading.SpinWait.SpinUntil(()=>send.VerificationIssue!=null,3000)&&
                !System.Threading.SpinWait.SpinUntil(()=>review.IsCompleted,300),
                "Discarding one recipient does not interrupt preparation for a remaining friend.");
            last.Phase="discarded";
            check(System.Threading.SpinWait.SpinUntil(()=>review.IsCompleted,3000)&&review.GetAwaiter().GetResult()&&send.VerificationIssue==null,
                "After the last recipient discards, the verification review releases the worker without a user decision.");

            var folder=Directory.CreateDirectory(service.Folder(send)).FullName;
            string part=Safe.In(folder,"pack.zip.part");
            File.WriteAllText(part,"unfinished send");
            send.PayloadHash=Safe.Hash(part);send.Size=new FileInfo(part).Length;send.Paused=true;
            var worker=System.Threading.Tasks.Task.Run(()=>{
                try{service.PrepareDeferred(send,null,null,null,false,null);return false;}
                catch(OperationCanceledException){return true;}
            });
            check(System.Threading.SpinWait.SpinUntil(()=>worker.IsCompleted,3000)&&worker.GetAwaiter().GetResult()&&
                send.Stage==null&&send.Error==null&&!File.Exists(Safe.In(folder,"ready.json")),
                "A paused sender stops waiting when no recipient is left and never advertises an abandoned ZIP.");
            send.Completed=true;
            service.CleanupCompletedTransfers();
            check(!Directory.Exists(folder),"The completed send can release its partial ZIP after every recipient discards.");
        }
    }
    static void ReceiverArtifacts(string root,Action<bool,string> check) {
        var catalog=new FixedCatalog{Packages=new List<FixedMod>()};
        string game=Directory.CreateDirectory(Safe.In(root,"game")).FullName,data=Directory.CreateDirectory(Safe.In(root,"data")).FullName;
        File.WriteAllText(Safe.In(game,".fixture-only"),"fixture");
        Directory.CreateDirectory(Safe.In(game,"mods"));File.WriteAllText(Safe.In(game,"mods/changed.txt"),"original user content");
        string zip=Pack(root,new Dictionary<string,string>{{"mods/changed.txt","updated"},{"mods/new.txt","new"}});
        var installer=new InstalledSnapshotInstaller(game,data,catalog,true);
        string id=installer.Install(zip,Safe.Hash(zip),null,chooseVersion:difference=>true);
        var flags=BindingFlags.NonPublic|BindingFlags.Instance;
        var receipt=(InstalledSnapshotInstaller.Receipt)typeof(InstalledSnapshotInstaller).GetMethod("Read",flags).Invoke(installer,new object[]{id});
        var changed=receipt.Files.Single(file=>file.Path=="mods/changed.txt");var added=receipt.Files.Single(file=>file.Path=="mods/new.txt");
        Func<InstalledSnapshotInstaller.Change,string> backup=file=>(string)typeof(InstalledSnapshotInstaller).GetMethod("BackupPath",flags).Invoke(installer,new object[]{receipt,file.Path});
        string required=backup(changed),redundant=backup(added);File.WriteAllText(redundant,"unused transfer backup");
        string stage=Directory.CreateDirectory(Safe.In(game,".mod-loader-snapshot-"+id)).FullName;
        string staged=Safe.In(stage,Fingerprint(added.Path)),rollback=Safe.In(stage,Fingerprint(changed.Path)+".rollback");
        File.WriteAllText(staged,"completed staging");File.WriteAllText(rollback,"temporary rollback");
        string unknown=Safe.In(stage,"manual-note.txt");File.WriteAllText(unknown,"not loader output");
        var done=Session(false,true,true);done.ReceiptId=id;done.Destination=game;
        var legacy=Session(false,true);legacy.ReceiptId=id;legacy.Destination=game;legacy.Paused=true;
        var interrupted=Session(false,false,true);interrupted.ReceiptId=id;interrupted.Destination=game;interrupted.Held=true;
        string payload,legacyPayload,interruptedPayload,privateRoot=Safe.In(root,"receiver"),store=Safe.In(root,"received-transport");
        using(var service=new P2PService(privateRoot,store,true)) {
            service.Sessions.AddRange(new[]{done,legacy,interrupted});payload=Payload(service,done);legacyPayload=Payload(service,legacy);interruptedPayload=Payload(service,interrupted);Persist(service);
        }
        using(var service=new P2PService(privateRoot,store,true)) {
            check(Directory.Exists(payload),"A receiver waits for its authenticated installation receipt before freeing the last received package.");
            done=service.Sessions.Single(s=>s.Id==done.Id);legacy=service.Sessions.Single(s=>s.Id==legacy.Id);
            using(var locked=new FileStream(rollback,FileMode.Open,FileAccess.Read,FileShare.Read)) {
                service.EnableInstalledReceive(catalog,data,true);
                check(!Directory.Exists(payload)&&done.CleanupPending&&File.Exists(rollback),"A completed lifecycle receiver frees its ZIP offline even if a temporary rollback file needs a later deletion retry.");
            }
            done.NextCleanupUtc=DateTime.MinValue;legacy.NextCleanupUtc=DateTime.MinValue;service.CleanupCompletedTransfers();
            check(!File.Exists(staged)&&!File.Exists(rollback)&&!File.Exists(redundant),"Completed staging, rollback copies and backups unused by the uninstall receipt are removed.");
            check(File.Exists(required)&&File.ReadAllText(required)=="original user content", "The one original needed for safe uninstall remains intact.");
            check(File.Exists(unknown)&&File.Exists(zip),"Unknown files and the original source archive remain intact.");
            check(done.InstallArtifactsCleaned&&!done.CleanupPending&&installer.Status(id,"fixture/default")==GeneralModInstaller.Installed,"The receipt still recognizes the installed mod after temporary cleanup.");
            check(Directory.Exists(legacyPayload),"Legacy receivers retain their transport index until the old sender acknowledges delivery.");
            legacy.TransportReleased=true;Persist(service);service.CleanupCompletedTransfers();
            check(!Directory.Exists(legacyPayload),"A durable legacy acknowledgment releases the ZIP even if the old session remained paused.");
            check(Directory.Exists(interruptedPayload),"An interrupted receiver retains its entire transport for resume.");
            Directory.CreateDirectory(stage);File.WriteAllText(staged,"resume data");
            receipt.Status="installing";typeof(InstalledSnapshotInstaller).GetMethod("Save",flags).Invoke(installer,new object[]{receipt});
            check(!installer.CleanupCompletedArtifacts(id)&&File.Exists(staged),"An in-progress installation journal retains its staged files and rollback data.");
            receipt.Status="installed";typeof(InstalledSnapshotInstaller).GetMethod("Save",flags).Invoke(installer,new object[]{receipt});
            installer.CleanupCompletedArtifacts(id);
            var next=Pack(Directory.CreateDirectory(Safe.In(root,"repeat")).FullName,new Dictionary<string,string>{
                {"mods/changed.txt","updated"},{"mods/new.txt","new"},{"mods/another.txt","extra"}});
            string again=installer.Install(next,Safe.Hash(next),null,receivingP2P:true,syncBackup:false);
            check(again!=id&&Directory.GetFiles(data,"*.bin",SearchOption.AllDirectories).Length==1,
                "A later P2P receipt shares the required uninstall original instead of copying it.");
            installer.Remove(id,new[]{"fixture/default"},null);
            installer.CleanupCompletedArtifacts(id);
            check(File.Exists(required)&&File.ReadAllText(Safe.In(game,"mods/changed.txt"))=="updated",
                "Removing the original owner preserves the remaining receipt and its one restore source.");
            installer.Remove(again,new[]{"fixture/default"},null);
            check(!File.Exists(required),"Uninstall releases the shared original after the final owner restores it.");
            check(File.ReadAllText(Safe.In(game,"mods/changed.txt"))=="original user content"&&!File.Exists(Safe.In(game,"mods/new.txt")),"Uninstall still restores the preexisting file and removes only the mod's new file after cleanup.");
        }
    }
    static void UnsafeTargets(string root,Action<bool,string> check) {
        var session=Session(true,true);
        string store=Directory.CreateDirectory(Safe.In(root,"overlap")).FullName;
        string privateRoot=Directory.CreateDirectory(Safe.In(store,session.Id+"/private")).FullName;
        using(var service=new P2PService(privateRoot,store,true)) {
            service.Sessions.Add(session);string payload=Payload(service,session);Persist(service);service.CleanupCompletedTransfers();
            check(Directory.Exists(payload)&&File.Exists(Safe.In(privateRoot,"sessions.json"))&&session.CleanupPending,
                "An unsafe transport path cannot delete its own private session records.");
        }
        session=Session(true,true);privateRoot=Safe.In(root,"overlap-private");
        using(var service=new P2PService(privateRoot,Safe.In(root,"game-overlap"),true)) {
            service.Sessions.Add(session);string payload=Payload(service,session);session.Destination=payload;
            File.WriteAllText(Safe.In(payload,"game-file.txt"),"preserve");Persist(service);service.CleanupCompletedTransfers();
            check(File.Exists(Safe.In(payload,"game-file.txt"))&&session.CleanupPending,
                "A saved destination overlapping the transport cannot turn completion cleanup into a game-folder deletion.");
        }
    }
    static string Fingerprint(string path){return InstalledSnapshot.Hash(Encoding.UTF8.GetBytes(path)).Substring(0,32);}
    static void BackupRetention(string root,Action<bool,string> check){
        string part=Safe.In(root,"verified.part"),final=Safe.In(root,"verified.zip");
        File.WriteAllText(part,"verified");
        int retries=0;
        using(var handle=new FileStream(part,FileMode.Open,FileAccess.Read,FileShare.Read)){
            P2PService.PromoteVerifiedPack(part,final,()=>{retries++;handle.Dispose();});
        }
        check(retries==1&&File.ReadAllText(final)=="verified"&&!File.Exists(part),
            "A temporary reader lock retries only the verified rename.");
        File.WriteAllText(part,"different");
        bool refused=false;
        try{P2PService.PromoteVerifiedPack(part,final,()=>retries++);}catch(IOException){refused=true;}
        check(refused&&retries==1&&File.ReadAllText(final)=="verified","A conflicting final ZIP is never overwritten.");
        var catalog=new FixedCatalog{Packages=new List<FixedMod>()};
        string game=Directory.CreateDirectory(Safe.In(root,"retention")).FullName;
        string data=Directory.CreateDirectory(Safe.In(root,"syncdata")).FullName;
        File.WriteAllText(Safe.In(game,".fixture-only"),"test");
        Directory.CreateDirectory(Safe.In(game,"mods"));
        string path=Safe.In(game,"mods/version.txt");
        File.WriteAllText(path,"before");
        var installer=new InstalledSnapshotInstaller(game,data,catalog,true);
        Func<string,string> pack=version=>Pack(Directory.CreateDirectory(Safe.In(root,"v"+version)).FullName,
            new Dictionary<string,string>{{"mods/version.txt",version},{"mods/added.txt","added"}});
        Func<string,bool?,string> receive=(zip,backup)=>installer.Install(zip,Safe.Hash(zip),null,
            chooseVersion:change=>true,receivingP2P:true,syncBackup:backup);
        Func<string[]> archives=()=>Directory.GetFiles(data,"*.zip",SearchOption.AllDirectories);
        var observations=new List<long>();
        string damaged=pack("corrupt"),expected=Safe.Hash(damaged);
        using(var input=new FileStream(damaged,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){
            long offset=input.Length/2;
            input.Position=offset;
            int value=input.ReadByte();
            input.Position=offset;
            input.WriteByte((byte)(value^1));
        }
        bool rejected=false;
        try{installer.Install(damaged,expected,null,chooseVersion:change=>true,receivingP2P:true);}
        catch(IOException ex){rejected=ex.Message.Contains("não corresponde ao convite");}
        check(rejected&&File.ReadAllText(path)=="before"&&!File.Exists(Safe.In(game,"mods/added.txt"))&&archives().Length==0,
            "A one-bit transfer error fails package verification before any write or backup.");
        string first=pack("1");
        receive(first,null);
        check(archives().Length==0&&!Directory.GetFiles(data,"*.bin",SearchOption.AllDirectories).Any(),
            "No explicit backup consent means no permanent ZIP or per-file copy.");
        observations.Add(0);
        string second=pack("2");
        string id=receive(second,true);
        using(var service=new P2PService(Safe.In(root,"postcommit"),Safe.In(root,"after"),true)){
            service.EnableInstalledReceive(catalog,data,true);
            var incoming=Session(false,false,true);
            incoming.Destination=game;incoming.TransactionId=id;incoming.ModsOnly=true;
            service.Sessions.Add(incoming);
            string folder=Payload(service,incoming);
            int calls=0;
            service.RegisterProject=session=>{calls++;return session.ReceiptId==id&&calls>1;};
            bool blocked=false;
            try{service.DiscardIncoming(incoming);}catch(IOException){blocked=true;}
            check(blocked&&!incoming.Discarded&&Directory.Exists(folder),"An unsaved committed project stays recoverable.");
            service.DiscardIncoming(incoming);
            check(calls==2&&incoming.ListImported&&incoming.Discarded&&!incoming.Completed&&incoming.SyncBackupAvailable&&incoming.InstallArtifactsCleaned&&
                File.ReadAllText(path)=="2"&&!Directory.Exists(folder),"Discard after commit keeps registration and backup without confirming parity.");
        }
        check(installer.HasSyncBackup(id)&&archives().Length==1,"A single backup is created on request.");
        string retained=archives().Single();
        observations.Add(new FileInfo(retained).Length);
        using(var zip=ZipFile.OpenRead(retained))
            check(zip.Entries.Single().FullName=="mods/version.txt","Only replaced content is stored.");
        string third=pack("3");
        bool failed=false;
        try{installer.Install(third,Safe.Hash(third),null,failAfter:1,chooseVersion:change=>true,
            receivingP2P:true,syncBackup:true);}catch(IOException){failed=true;}
        check(failed&&File.ReadAllText(path)=="2"&&archives().Single()==retained,"A failed sync rolls back without retiring the previous backup.");
        string newest=receive(third,true);
        check(!File.Exists(retained)&&installer.HasSyncBackup(newest)&&archives().Length==1,
            "The new confirmed backup replaces the previous one instead of accumulating copies.");
        observations.Add(new FileInfo(archives().Single()).Length);
        check(receive(third,true)==newest&&archives().Length==1,"An unchanged repeat does not multiply backups.");
        FileStream restoreLock=null;
        bool interrupted=false;
        try{
            installer.RestoreSyncBackup(newest,()=>{
                restoreLock=File.OpenRead(path);
                throw new IOException("Test interruption during restoration");
            });
        }catch(IOException){interrupted=true;}
        finally{if(restoreLock!=null)restoreLock.Dispose();}
        check(interrupted&&restoreLock!=null&&installer.HasSyncBackup(newest)&&
            Directory.GetFiles(game,"*.rollback",SearchOption.AllDirectories).Any(),
            "Blocked restoration retains its recovery data.");
        new InstalledSnapshotInstaller(game,data,catalog,true).RestoreSyncBackup(newest);
        check(File.ReadAllText(path)=="2"&&File.Exists(Safe.In(game,"mods/added.txt"))&&archives().Length==0,
            "Restoration releases the consumed backup without removing new files.");
        observations.Add(0);
        check(!Directory.GetFiles(data,"*.part",SearchOption.AllDirectories).Any()&&
            !Directory.GetDirectories(game,".mod-loader-*").Any(),"No partial archive or rollback tree remains.");
        Safe.WriteJson(Safe.In(root,"storage.json"),new{BackupBytes=observations});
    }
    static void PrivatePayloads(string root,Action<bool,string> check){
        int index=0;
        foreach(var file in new Dictionary<string,string>{
            {"mods/settings.cfg","username=fixture"},{"mods/config.json","{\"nested\":{\"sessionId\":\"fixture\"}}"},
            {"mods/savegames/local.txt","fixture"},{"mods/local.preset","fixture"}}){
            string zip=Pack(Directory.CreateDirectory(Safe.In(root,"private-"+index++)).FullName,
                new Dictionary<string,string>{{file.Key,file.Value}});
            bool refused=false;
            try{InstalledSnapshot.Read(zip,Safe.Hash(zip),new FixedCatalog{Packages=new List<FixedMod>()});}
            catch(IOException){refused=true;}
            check(refused,"Private payload refused: "+file.Key);
        }
    }
    static void BlockedRollback(string root,Action<bool,string> check){
        string game=Directory.CreateDirectory(Safe.In(root,"locked-rollback")).FullName;
        string data=Safe.In(root,"rollback-data"),target=Safe.In(game,"mods/replace.txt");
        File.WriteAllText(Safe.In(game,".fixture-only"),"test");
        Directory.CreateDirectory(Safe.In(game,"mods"));
        File.WriteAllText(target,"original");
        var catalog=new FixedCatalog{Packages=new List<FixedMod>()};
        string zip=Pack(Directory.CreateDirectory(Safe.In(root,"locked-pack")).FullName,new Dictionary<string,string>{{"mods/replace.txt","incoming"}});
        string hash=Safe.Hash(zip);
        string abandoned=Guid.NewGuid().ToString("N");
        string oldStage=Directory.CreateDirectory(Safe.In(game,".mod-loader-snapshot-"+abandoned)).FullName;
        File.WriteAllText(Safe.In(oldStage,new string('a',32)),"partial");
        File.WriteAllText(Safe.In(oldStage,new string('c',32)+".pending"),"not committed");
        string recovery=Safe.In(oldStage,new string('b',32)+".rollback");
        File.WriteAllText(recovery,"original");
        bool refused=false;
        try{new InstalledSnapshotInstaller(game,data,catalog,true).DiscardInterrupted(abandoned,zip,hash);}
        catch(IOException){refused=true;}
        check(refused&&File.ReadAllText(recovery)=="original","An absent receipt does not authorize deleting recovery data.");
        File.Delete(recovery);
        foreach(bool backup in new[]{false,true}){
            var installer=new InstalledSnapshotInstaller(game,data,catalog,true);
            string transaction=null;
            FileStream locked=null;
            bool failed=false;
            try{
                installer.Install(zip,hash,message=>{
                    if(!message.StartsWith("Instalado: ",StringComparison.Ordinal))return;
                    locked=File.OpenRead(target);
                    throw new IOException("Test failure after replacement");
                },transaction:id=>transaction=id,chooseVersion:change=>true,receivingP2P:true,syncBackup:backup,previousTransaction:abandoned);
            }catch(IOException){failed=true;}
            finally{if(locked!=null)locked.Dispose();}
            check(!Directory.Exists(oldStage),"Resuming removes the interrupted extraction before allocating another.");
            check(failed&&locked!=null&&Directory.GetFiles(game,"*.rollback",SearchOption.AllDirectories).Length==1,
                "A failed reversal must retain the verified original until recovery.");
            string recoveryFile=Directory.GetFiles(game,"*.rollback",SearchOption.AllDirectories).Single();
            bool blocked=false;
            using(File.OpenRead(recoveryFile)){
                try{new InstalledSnapshotInstaller(game,data,catalog,true).DiscardInterrupted(transaction,zip,hash);}
                catch(IOException){blocked=true;}
            }
            check(blocked&&File.ReadAllText(target)=="original"&&File.Exists(recoveryFile),
                "A locked journal copy must remain retryable after a durable reversal.");
            new InstalledSnapshotInstaller(game,data,catalog,true).DiscardInterrupted(transaction,zip,hash);
            check(File.ReadAllText(target)=="original"&&Directory.GetDirectories(game,".mod-loader-*").Length==0&&
                Directory.GetFiles(data,"*.zip",SearchOption.AllDirectories).Length==0,
                "Retrying discard restores the original and releases temporary backups.");
        }
    }

    static void GameVersions(Action<bool,string> check){
        const string baseline="3.0.5813403";
        FixedData.ValidateRelease("2.5",baseline,baseline);
        FixedData.ValidateRelease("2.50","3.0.5813404",baseline);
        FixedData.ValidateRelease("2.51","3.0.5832351",baseline);
        FixedData.ValidateRelease("2.6","2.6.0.0",baseline);
        FixedData.ValidateRelease("3.0","1.0",baseline);
        Action<string,string> reject=(version,build)=>{
            bool rejected=false;
            try{FixedData.ValidateRelease(version,build,baseline);}catch(IOException){rejected=true;}
            check(rejected,"Reject older or unknown game metadata "+version+" / "+build);
        };
        reject("2.31","3.0.9999999");
        reject("2.50","3.0.999");
        reject("2.51beta",baseline);
        reject("2.51","unknown");
    }

    static void GenericRetirement(string root,Action<bool,string> check,bool cyberpunk=false){
        var catalog=new FixedCatalog{Schema=1,Id="cleanup",GameVersion="2.5",GameFileVersion="2.5.0.0",
            Packages=new List<FixedMod>(),Defaults=new List<FixedDefault>()};
        const string settings="mods/fixture/settings.lua",unrelated="mods/fixture/local.lua",
            kept="r6/scripts/kept.reds",selected="archive/pc/mod/selected.archive";
        string main=cyberpunk?"r6/scripts/main.reds":"mods/fixture/main.lua";
        string obsolete=cyberpunk?"r6/audioware/old.yaml":"mods/fixture/old.lua";
        string independent=cyberpunk?"r6/scripts/other.reds":"mods/other/main.lua";
        string game=cyberpunk?OnlineTests.Fixture(root,"gr",true):Directory.CreateDirectory(Safe.In(root,"gr")).FullName;
        if(cyberpunk)FixedData.ValidateGame(game,catalog.Packages,catalog.GameFileVersion);
        string data=Directory.CreateDirectory(Safe.In(root,"gd")).FullName;
        File.WriteAllText(Safe.In(game,".fixture-only"),"fixture");
        Func<string,GeneralModEntry> version=number=>new GeneralModEntry{Id="fixture",Name="Fixture",DefaultVariant="default",
            Variants=new List<GeneralModVariant>{new GeneralModVariant{Id="default",Name="Default",Sources=new List<string>{
                "https://github.com/example/coop-fixture/releases/download/v"+number+"/CoopFixture-"+number+".zip"}}}};
        var previous=version("1.0.0");
        var local=new GeneralModState{Destination=game};
        local.List.Mods.Add(previous);
        new GeneralModLibrary(Safe.In(data,"lista.json")).Save(local);
        var generic=new GeneralModInstaller(game,Safe.In(data,"Instalacoes"));
        Action<string,string,Dictionary<string,string>> install=(name,key,files)=>{
            string archive=Safe.In(root,name+".zip");
            using(var zip=ZipFile.Open(archive,ZipArchiveMode.Create))
                foreach(var pair in files)
                    using(var writer=new StreamWriter(zip.CreateEntry(pair.Key).Open()))writer.Write(pair.Value);
            generic.Install(archive,key,null);
        };
        var prior=new Dictionary<string,string>{{main,"return 1"},{obsolete,"return 0"},{settings,"return { localSetting = 1 }"}};
        if(cyberpunk){prior.Add(kept,"module Kept");prior.Add(selected,"old archive");}
        install("prior",P2PPack.Slot(previous,previous.Variants.Single(),0),prior);
        File.WriteAllText(Safe.In(game,unrelated),"local script");
        var manifest=new InstalledSnapshotManifest{Name="Fixture",Game="generic",ModsOnly=true};
        if(cyberpunk){manifest.Game="cyberpunk2077";manifest.GameFileVersion=catalog.GameFileVersion;}
        manifest.List.Mods.Add(version("2.0.0"));
        manifest.List.Mods.Add(new GeneralModEntry{Id="other",Name="Other",DefaultVariant="default",
            Variants=new List<GeneralModVariant>{new GeneralModVariant{Id="default",Name="Default",
                Sources=new List<string>{"installed://other/default"}}}});
        string pack=Safe.In(root,"replacement.zip");
        using(var zip=ZipFile.Open(pack,ZipArchiveMode.Create)){
            foreach(var pair in new Dictionary<string,string>{{main,"return 2"},{independent,"return 3"}}){
                byte[] bytes=Encoding.UTF8.GetBytes(pair.Value);
                var file=new InstalledSnapshotFile{Path=pair.Key,Kind="file",Sha256=InstalledSnapshot.Hash(bytes),Size=bytes.Length,
                    Owners=new List<string>{pair.Key==main?"fixture/default":"other/default"}};
                manifest.Files.Add(file);
                using(var stream=zip.CreateEntry(InstalledSnapshot.Entry(file)).Open())stream.Write(bytes,0,bytes.Length);
            }
            using(var writer=new StreamWriter(zip.CreateEntry("manifest.json").Open(),new UTF8Encoding(false)))
                writer.Write(Safe.Json.Serialize(manifest));
        }
        string hash=Safe.Hash(pack);
        var preview=InstalledSnapshot.Read(pack,hash,catalog);
        var installer=new InstalledSnapshotInstaller(game,data,catalog,true);
        Func<bool,int,string> receive=(backup,fail)=>installer.Install(pack,hash,null,failAfter:fail,
            chooseVersion:change=>true,chooseUpdates:count=>backup,receivingP2P:true,modsOnlyPreview:preview,syncBackup:backup);
        Func<string,string> read=path=>File.ReadAllText(Safe.In(game,path));
        if(cyberpunk){
            string unknown=receive(false,-1);
            check(installer.ReadLocalUnavailable(unknown).SequenceEqual(new[]{"fixture"})&&read(main)=="return 1"&&
                read(obsolete)=="return 0"&&read(kept)=="module Kept"&&read(selected)=="old archive",
                "Without the host's NightCoop inventory no old Cyberpunk payload is retired.");
            // The review groups eligible files of one owner. A divergent
            // host script is review-only, separate from the local archive.
            preview.NightCoopExtraHashes=new Dictionary<string,string>{
                {FixedInstaller.SyncFolderId(kept),InstalledSnapshot.Hash(Encoding.UTF8.GetBytes("module OtherBuild"))}};
            var native=new FixedInstaller(catalog,game,true);
            var review=native.PlanNightCoopExtras(preview,()=>{},data);
            var approved=review.Single(extra=>extra.CanBackup&&extra.Files.Any(file=>file.Path==selected)).Files.ToList();
            check(review.Any(extra=>extra.Different&&!extra.CanBackup&&extra.Files.Any(file=>file.Path==kept))&&approved.Count==1,
                "The old generic package includes separate reviewed extras to keep and to back up.");
            string updated=installer.Install(pack,hash,null,chooseVersion:change=>true,chooseUpdates:count=>false,
                receivingP2P:true,modsOnlyPreview:preview,syncBackup:false,exactCleanup:approved);
            check(installer.ReadLocalUnavailable(updated).Length==0&&read(main)=="return 2"&&
                !File.Exists(Safe.In(game,obsolete))&&read(kept)=="module Kept"&&read(selected)=="old archive",
                "The version transaction leaves both reviewed NightCoop extras intact and retires only obsolete non-inventory data.");
            native.ApplySyncCleanup(approved,preview,preview.Files.Select(file=>file.Path),message=>{},data);
            check(read(kept)=="module Kept"&&!File.Exists(Safe.In(game,selected)),
                "The separate extras backup moves only the approved archive.");
            native.Undo(message=>{});
            check(read(kept)=="module Kept"&&read(selected)=="old archive","Undo restores the explicitly selected archive byte for byte.");
            return;
        }
        bool failed=false;
        try{receive(true,1);}catch(IOException){failed=true;}
        check(failed&&read(main)=="return 1"&&read(obsolete)=="return 0"&&!File.Exists(Safe.In(game,independent)),
            "Rolling back a failed P2P update restores removed scripts and replacements together.");
        File.WriteAllText(Safe.In(game,obsolete),"user edit");
        string partial=receive(false,-1);
        check(installer.ReadLocalUnavailable(partial).SequenceEqual(new[]{"fixture"})&&read(obsolete)=="user edit"&&
            read(main)=="return 1"&&read(independent)=="return 3"&&installer.ReadManifest(partial).List.Mods.Single().Id=="other",
            "Modified obsolete scripts block only their own mod and prevent a false full-install receipt.");
        File.WriteAllText(Safe.In(game,obsolete),"return 0");
        install("shared","another/default/0/shared",new Dictionary<string,string>{{obsolete,"return 0"}});
        partial=receive(false,-1);
        check(installer.ReadLocalUnavailable(partial).SequenceEqual(new[]{"fixture"})&&read(obsolete)=="return 0"&&read(main)=="return 1",
            "Another generic receipt sharing the old script prevents its removal.");
        generic.Remove("another/default/0/shared",forgetOnly:true);
        Func<bool,string> interrupt=backup=>{
            string transaction=null;
            try{
                installer.Install(pack,hash,message=>{
                    if(message.EndsWith(obsolete,StringComparison.Ordinal))throw new OperationCanceledException();
                },chooseVersion:change=>true,chooseUpdates:count=>backup,receivingP2P:true,modsOnlyPreview:preview,
                    syncBackup:backup,transaction:value=>transaction=value);
            }catch(OperationCanceledException){return transaction;}
            throw new IOException("Expected an interruption after retiring the old script.");
        };
        string discarded=interrupt(false);
        check(!File.Exists(Safe.In(game,obsolete))&&installer.DiscardInterrupted(discarded,pack,hash)==null&&
            read(main)=="return 1"&&read(obsolete)=="return 0"&&!Directory.GetFiles(data,"*.zip",SearchOption.AllDirectories).Any(),
            "Discard after removing an old script restores it even without an optional backup.");
        string pending=interrupt(true);
        string id=receive(true,-1);
        check(id==pending&&installer.ReadLocalUnavailable(id).Length==0&&read(main)=="return 2"&&!File.Exists(Safe.In(game,obsolete))&&
            read(settings)=="return { localSetting = 1 }"&&read(unrelated)=="local script"&&installer.HasSyncBackup(id),
            "A resumed generic release retires its unchanged obsolete script, preserving settings and loose files.");
        installer.RestoreSyncBackup(id);
        check(read(main)=="return 1"&&read(obsolete)=="return 0"&&!installer.HasSyncBackup(id),
            "The optional P2P backup restores the obsolete script along with the replaced version.");
    }

    static string Pack(string root,Dictionary<string,string> files) {
        var manifest=new InstalledSnapshotManifest{Name="Fixture",Game="generic"};
        manifest.List.Mods.Add(new GeneralModEntry{Id="fixture",Name="Fixture",DefaultVariant="default",Variants=new List<GeneralModVariant>{
            new GeneralModVariant{Id="default",Name="Default",Sources=new List<string>{"installed://fixture/default"}}}});
        string path=Safe.In(root,"original-package.zip");
        using(var zip=ZipFile.Open(path,ZipArchiveMode.Create)) {
            foreach(var pair in files) {
                byte[] bytes=Encoding.UTF8.GetBytes(pair.Value);string hash=InstalledSnapshot.Hash(bytes);
                manifest.Files.Add(new InstalledSnapshotFile{Path=pair.Key,Kind="file",Sha256=hash,Size=bytes.Length,Owners=new List<string>{"fixture/default"}});
                using(var stream=zip.CreateEntry("files/"+hash).Open())stream.Write(bytes,0,bytes.Length);
            }
            using(var writer=new StreamWriter(zip.CreateEntry("manifest.json").Open(),new UTF8Encoding(false)))writer.Write(Safe.Json.Serialize(manifest));
        }
        return path;
    }
}
