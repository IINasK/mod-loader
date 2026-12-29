using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;

internal static class GeneralP2PLifecycleTests {
    static readonly FixedCatalog Catalog=new FixedCatalog{
        Schema=1,Id="lifecycle",GameVersion="2.5",GameFileVersion="2.5.0.0",
        Packages=new List<FixedMod>(),Defaults=new List<FixedDefault>()
    };

    internal static void Run(string parent,string helper){
        string root=OnlineTests.NestedRoot(parent,"lifecycle-");
        Directory.CreateDirectory(root);
        var checks=new List<string>();
        try{
            SharedNotice(root,checks);
            Network(root,helper,checks);
            Rollback(root,checks);
            Safe.WriteJson(Path.Combine(root,"resultado-p2p-lifecycle.json"),new{Passed=true,Tests=checks});
        }catch(Exception ex){
            Safe.WriteJson(Path.Combine(root,"resultado-p2p-lifecycle.json"),new{Passed=false,Tests=checks,Error=ex.ToString()});
            throw;
        }
    }

    static void SharedNotice(string root,List<string> checks){
        string path=Safe.In(root,"shared-notice.json");
        Safe.WriteJson(path,"previous notice");
        using(var reader=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read)){
            Check(checks,!Safe.TryWriteSharedJson(path,"new notice")&&File.ReadAllText(path)=="\"previous notice\""&&
                !Directory.GetFiles(root,"*.tmp").Any(),
                "A locked P2P notice preserves the previous state and does not leave temporary files.");
        }
        Check(checks,Safe.TryWriteSharedJson(path,"new notice")&&File.ReadAllText(path)=="\"new notice\"",
            "The receiver can publish the new P2P notice after the helper releases the previous file.");
        string directory=Safe.In(root,new string('x',Math.Max(1,190-root.Length-1)));
        string receipt=Safe.In(directory,new string('a',32)+".json");
        Safe.WriteJson(receipt,"received");
        Safe.WriteJson(receipt,"updated");
        Check(checks,File.ReadAllText(receipt)=="\"updated\""&&!Directory.GetFiles(directory,"*.tmp").Any(),
            "A receipt in a deep project folder saves and replaces without expanding its temporary filename.");
        string data=Safe.In(root,"blob.dat");
        File.WriteAllText(data,"from host");
        string hash=Safe.Hash(data);
        string blob=Safe.In(directory,hash+".zip");
        Safe.CopyAtomic(data,blob,hash);
        System.Threading.Tasks.Parallel.For(0,4,i=>Safe.CopyAtomic(data,blob,hash));
        bool rejected=false;
        try{Safe.CopyAtomic(data,blob,new string('0',64));}catch(IOException){rejected=true;}
        Check(checks,rejected&&Safe.Hash(blob)==hash&&Directory.GetFiles(directory).Length==2,
            "Concurrent copies of a deep package preserve its contents and a failed check leaves no temporary file.");
    }

    internal static void RunEngine(string parent,string helper){
        string root=OnlineTests.NestedRoot(parent,"engine-");
        Directory.CreateDirectory(root);
        string ready=Safe.In(root,".fixture-engine");
        File.WriteAllText(ready,"");
        string home=Safe.In(root,"syncthing");
        var checks=new List<string>();
        string identity;
        var launch=new ProcessStartInfo(typeof(GeneralP2PLifecycleTests).Assembly.Location,
            "--self-test-p2p-engine-owner \""+root+"\" \""+helper+"\""){UseShellExecute=false,CreateNoWindow=true};
        using(var owner=Process.Start(launch)){
            try{
                Wait(()=>owner.HasExited||new FileInfo(ready).Length>0,"Fixture owner did not start the helper.");
                if(owner.HasExited)throw new IOException("Fixture owner exited before starting the helper.");
                identity=File.ReadAllText(ready);
                Check(checks,P2PInvite.DeviceValid(identity),"The fixture launched the verified Syncthing helper.");
            }finally{if(!owner.HasExited)owner.Kill();owner.WaitForExit();}
        }
        using(var reopened=new SyncthingEngine(home,true)){
            reopened.Start(helper);
            Check(checks,reopened.Running&&reopened.Device==identity,
                "An abruptly closed Mod Loader releases Syncthing and reopens with the same identity.");
        }
        using(var reopened=new SyncthingEngine(home,true)){
            reopened.Start(helper);
            Check(checks,reopened.Device==identity,"Normal close also releases the helper.");
        }
        string log=Safe.In(root,"startup.log");
        GeneralStyle.Language="en";
        File.WriteAllText(log,"Failed to acquire lock: is another Syncthing instance already running?");
        Check(checks,SyncthingEngine.StartupFailure(log,0,1).Message.Contains("previous helper"),
            "A fresh lock error identifies the previous helper.");
        Check(checks,!SyncthingEngine.StartupFailure(log,new FileInfo(log).Length,1).Message.Contains("previous helper"),
            "An older lock error does not hide a different current startup failure.");
        Safe.WriteJson(Safe.In(root,"resultado-p2p-engine.json"),new{Passed=true,Tests=checks});
    }

    internal static void RunEngineOwner(string root,string helper){
        string ready=Safe.In(root,".fixture-engine");
        if(!File.Exists(ready)||!System.Text.RegularExpressions.Regex.IsMatch(root,@"(?i)[\\/]online-testes-[a-f0-9]{32}(?:[\\/]|$)"))
            throw new IOException("O teste exige uma pasta de simulação isolada.");
        using(var engine=new SyncthingEngine(Safe.In(root,"syncthing"),true)){
            engine.Start(helper);
            File.WriteAllText(ready,engine.Device);
            Thread.Sleep(60000);
        }
    }

    static void Network(string root,string helper,List<string> checks){
        var source=Source(root,"host","shared.txt","from host");
        string left=Target(root,"left"),right=Target(root,"right"),leftData=Path.Combine(root,"left-data");
        var relay=Source(root,"friend","forwarded.txt","from friend",left,leftData);
        string thirdTarget=Target(root,"r");
        File.WriteAllText(Safe.In(left,"mods/shared.txt"),"original");
        source.Item1.List.Presets.Add(new GeneralModPreset{Id="all",Name="Com DLC Phantom Liberty",ModIds=source.Item1.List.Mods.Select(m=>m.Id).ToList()});
        source.Item1.List.Presets.Add(new GeneralModPreset{Id="no-pl",Name="Sem DLC Phantom Liberty",ModIds=source.Item1.List.Mods.Select(m=>m.Id).ToList()});
        source.Item1.SelectedPreset="no-pl";
        source.Item1.ManualUpdateMods.Add(source.Item1.List.Mods.Single().Id);
        var all=P2PService.ExportState(source.Item1,null,source.Item1.List.Mods.Select(item=>item.Id).ToArray(),true);
        var exported=InstalledSnapshot.Inspect(all,all.List.Mods.Select(mod=>mod.Id),Catalog,source.Item2,false,true);
        Check(checks,all.List.Presets.Count==2&&source.Item1.List.Presets[0].Id=="all"&&
            exported.List.Presets[0].Id=="no-pl"&&exported.Project.Presets[0].Id=="no-pl",
            "Exporting every preset puts the sender's selected preset first in both lists without reordering the source.");
        var gate=new ManualResetEventSlim();
        var host=Service(root,"host-peer",source.Item2,helper);
        var first=Service(root,"first-peer",leftData,helper);
        var second=Service(root,"second-peer",Path.Combine(root,"right-data"),helper);
        string thirdData=Path.Combine(root,"d");
        var third=Service(root,"third-peer",thirdData,helper);
        var library=new GeneralProjectStore(Path.Combine(root,"l"));
        third.RegisterProject=session=>{library.CreateReceived(session,thirdData,Catalog);return true;};
        try{
            first.ChooseVersion=_=>{gate.Wait(40000);return false;};
            host.SetPreparationState(source.Item1);
            first.SetPreparationState(relay.Item1);
            var sent=host.BeginDeferred(source.Item1,new[]{source.Item1.List.Mods.Single().Id},true,"no-pl");
            string invitation=host.Invitation(sent);
            Check(checks,P2PInvite.Decode(invitation).Schema==2&&!File.Exists(Safe.In(host.Folder(sent),"pack.zip")),
                "The new invitation creates no payload before a recipient connects.");
            var incoming=first.Accept(invitation,left,true);
            var incomingSecond=second.Accept(invitation,right,true);
            var incomingThird=third.Accept(invitation,thirdTarget,true);
            ConnectTo(first,host);ConnectTo(second,host);ConnectTo(third,host);
            Wait(()=>sent.Recipients.Length==3,"Three friends did not join the same invitation.");
            Wait(()=>sent.Recipients.Any(p=>p.Phase=="review")&&incomingSecond.Completed&&incomingThird.Completed,"The version review did not arrive while the other receiver completed.");
            Wait(()=>incomingThird.ListImported,"Installed transfer did not register its new project.");
            var project=library.Read().Projects.Single();
            var projectState=library.Load(project);
            Check(checks,project.Name=="Sem DLC Phantom Liberty"&&projectState.Destination==thirdTarget&&projectState.List.Presets.Single().Id=="no-pl"&&projectState.SnapshotReceipts.Count==1,
                "The chosen preset and installation receipt automatically create a separate project.");
            Check(checks,projectState.ManualUpdateMods.SequenceEqual(source.Item1.ManualUpdateMods),
                "The receiver saves the host's manual update preference from deferred transfers.");
            Check(checks,library.CreateReceived(incomingThird,thirdData,Catalog).Id==project.Id&&library.Read().Projects.Count==1,
                "Retrying registration does not duplicate the received project.");
            Check(checks,!sent.Completed&&File.Exists(Safe.In(host.Folder(sent),"pack.zip")),
                "The host retains its one ZIP while one recipient is choosing a version.");
            Check(checks,host.TransferStatus(sent).Percent==100&&host.TransferStatus(sent).Recipients.Any(line=>line.Caption.Contains(P2PService.PhaseLabel("review"))),
                "The sender can show 100% downloaded while installation is awaiting the version choice.");
            Check(checks,File.ReadAllText(Safe.In(left,"mods/shared.txt"))=="original",
                "A version review leaves the existing file intact.");

            incoming.Phase="installing";
            Wait(()=>host.TransferStatus(sent).Recipients.Any(line=>line.Indeterminate&&line.Caption.Contains(P2PService.PhaseLabel("installing"))),
                "An older receiver without progress must show an indeterminate installation.");
            incoming.InstallProgress=new P2PInstallProgress(false,2,5,"mods/shared.txt");
            Wait(()=>host.TransferStatus(sent).Recipients.Any(line=>line.Percent==40&&line.Caption.Contains("2/5")&&!line.Indeterminate),
                "The host did not receive verification progress while the receiver was busy.");
            incoming.InstallProgress=new P2PInstallProgress(true,3,5,"mods/shared.txt");
            Wait(()=>host.TransferStatus(sent).Recipients.Any(line=>line.Percent==60&&line.Caption.Contains("3/5")&&!line.Caption.Contains("mods/shared.txt")),
                "The host did not receive installation progress without the receiver's file path.");
            incoming.Phase="review";
            Check(checks,host.TransferStatus(sent).Percent==100&&!sent.Completed,"Remote installation progress does not change delivery completion.");
            var forwarded=first.BeginDeferred(relay.Item1,new[]{relay.Item1.List.Mods.Single().Id},true);
            var forwardedReceive=second.Accept(first.Invitation(forwarded),right,true);
            ConnectTo(second,first);
            Wait(()=>forwardedReceive.Completed,"The friend could not upload while its incoming version review was open.");
            Check(checks,File.ReadAllText(Safe.In(right,"mods/forwarded.txt"))=="from friend"&&!incoming.Completed,
                "A receiver can send a different sharing while awaiting a version choice.");

            var canceled=host.BeginDeferred(source.Item1,new[]{source.Item1.List.Mods.Single().Id},true);
            host.Pause(canceled);
            var canceledReceive=second.Accept(host.Invitation(canceled),right,true);
            Wait(()=>canceled.Recipients.Length==1,"The transfer to be canceled did not connect.");
            host.CancelSend(canceled);
            Wait(()=>!host.SnapshotSessions().Contains(canceled)&&!Directory.Exists(host.Folder(canceled)),
                "Canceling did not detach and clean the selected outgoing transport.");
            Check(checks,host.Engine.Running&&!sent.Completed&&File.Exists(Safe.In(host.Folder(sent),"pack.zip")),
                "Canceling an active transfer preserves another sharing on the same connection engine.");
            second.DiscardIncoming(canceledReceive);

            gate.Set();
            Wait(()=>incoming.Phase=="retry"&&incoming.Stage==null,"Keeping the current version did not defer installation.");
            string payload=Safe.In(first.Folder(incoming),"pack.zip");
            string zipHash=Safe.Hash(payload);
            first.Dispose();
            first=Service(root,"first-peer",leftData,helper,false);
            incoming=first.SnapshotSessions().Single(s=>!s.Sender);
            Check(checks,incoming.RecoveryPending&&Safe.Hash(payload)==zipHash,"A restart identifies the interrupted receiving session and preserves its ZIP.");
            first.PreserveInterrupted(incoming);
            first.Start(_=>{},helper);
            ConnectTo(first,host);
            Check(checks,incoming.Held&&!incoming.Completed&&Safe.Hash(payload)==zipHash,
                "Keeping for later preserves bytes and waits for an explicit retry.");
            first.ChooseVersion=_=>true;
            first.RetryInstalled(incoming,left);
            Wait(()=>incoming.Completed&&sent.Completed,"Retrying the original transfer did not install and acknowledge the package.");
            Check(checks,File.ReadAllText(Safe.In(left,"mods/shared.txt"))=="from host"&&host.Invitation(sent)==invitation,
                "The original invitation resumes installation and applies the accepted version.");
            Wait(()=>!Directory.Exists(host.Folder(sent))&&!Directory.Exists(first.Folder(incoming))&&!Directory.Exists(second.Folder(incomingSecond))&&!Directory.Exists(third.Folder(incomingThird)),
                "Confirmed transfers did not clean their payload directories.");
            Check(checks,sent.Recipients.All(p=>p.Phase=="installed"),"The sender finishes only after all three installation receipts arrive.");
        }finally{
            gate.Set();first.Dispose();second.Dispose();third.Dispose();host.Dispose();gate.Dispose();
        }
    }

    internal static void RunSync(string parent,string helper){
        string root=OnlineTests.NestedRoot(parent,"sync-");
        Directory.CreateDirectory(root);
        var checks=new List<string>();
        try{
            OnlineExtraCleanupTests.RunSyncOwnership(parent);
            Sync(root,helper,checks);
            CyberpunkSync(root,helper,checks);
            DirtyModsOnly(root,helper,checks);
            MixedInvitation(root,helper,checks);
            CleanInvitation(root,helper,checks);
            LateConflict(root,helper,checks);
            InterruptedOffer(root,helper,checks);
            Safe.WriteJson(Path.Combine(root,"resultado-p2p-sync.json"),new{Passed=true,Tests=checks});
        }catch(Exception ex){
            Safe.WriteJson(Path.Combine(root,"resultado-p2p-sync.json"),new{Passed=false,Tests=checks,Error=ex.ToString()});
            throw;
        }
    }

    static void Sync(string root,string helper,List<string> checks){
        var source=Source(root,"sync-host","same.txt","shared contents");
        source.Item1.List.Mods.AddRange(Source(root,"diff","different.txt","host version",source.Item1.Destination,source.Item2).Item1.List.Mods);
        source.Item1.List.Mods.AddRange(Source(root,"miss","missing.txt","missing payload",source.Item1.Destination,source.Item2).Item1.List.Mods);
        var ids=source.Item1.List.Mods.Select(mod=>mod.Id).ToArray();
        source.Item1.ManualUpdateMods.Add(ids[0]);
        string target=Target(root,"sync-receiver");
        string same=Safe.In(target,"mods/same.txt"),different=Safe.In(target,"mods/different.txt");
        File.WriteAllText(same,"shared contents");
        File.WriteAllText(different,"local version");
        var localOnly=Source(root,"local-only","local-only.txt","keep local",target,Path.Combine(root,"sync-data"));
        var stamp=new DateTime(2020,1,1,0,0,0,DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(same,stamp);
        using(var host=Service(root,"sync-host-p2p",source.Item2,helper))
        using(var friend=Service(root,"sync-friend-p2p",Path.Combine(root,"sync-data"),helper))
        using(var install=new ManualResetEventSlim()){
            host.SetPreparationState(source.Item1);
            friend.ChooseVersion=_=>install.Wait(40000);
            string broken=Safe.In(source.Item1.Destination,"mods/missing.txt");
            File.WriteAllText(broken,"changed before the check");
            var checking=host.BeginDeferred(source.Item1,ids,true,compareBeforePack:true);
            var watching=friend.Accept(host.Invitation(checking),target,true);
            ConnectTo(friend,host);
            Wait(()=>checking.VerificationIssue!=null,"The finished scan did not request a review of the changed file.");
            Wait(()=>{
                var progress=friend.TransferStatus(watching).HostScan;
                return progress!=null&&progress.Done==3&&progress.Total==3&&progress.Item==null&&!progress.Packing;
            },"The receiver did not get the authenticated scan counts.");
            checks.Add("The receiver gets the host's real scan counts without its local path or mod name.");
            host.CancelSend(checking);
            Wait(()=>!host.SnapshotSessions().Contains(checking),"The scan did not cancel.");
            Check(checks,watching.Discarded&&!Directory.Exists(friend.Folder(watching))&&watching.ReceiptClosed,
                "Host cancellation discards the waiting receiver without a local click.");
            File.WriteAllText(broken,"missing payload");
            foreach(bool full in new[]{false,true}){
                install.Reset();
                File.WriteAllText(different,"local version");
                var sent=host.BeginDeferred(source.Item1,ids,true,compareBeforePack:true);
                var invitation=host.Invitation(sent);
                var received=friend.Accept(invitation,target,true);
                if(!full){
                    friend.ReportDiagnosticFailure(received,"install_failed",new IOException("private C:\\Users\\fixture\\secret.txt"));
                    Check(checks,friend.LocalDiagnostics(received).Length==1&&host.ReceivedDiagnostics(sent).Length==0,
                        "A receiver failure is queued locally while the host is unreachable.");
                }
                ConnectTo(friend,host);
                Wait(()=>friend.HasSyncPreview(received),"The signed comparison preview did not reach the receiver. "+sent.Error);
                if(!full){
                    Wait(()=>host.ReceivedDiagnostics(sent).Any(report=>report.Phase=="install_failed"&&report.FailureType=="IOException"),
                        "The automatic report did not reach the approved host over P2P.");
                    Check(checks,!Safe.Json.Serialize(host.ReceivedDiagnostics(sent)).Contains("secret.txt"),
                        "The host receives the failure stage and type without the private exception message.");
                }
                string zip=Safe.In(host.Folder(sent),"pack.zip");
                Check(checks,P2PInvite.Decode(invitation).Schema==3&&!File.Exists(zip)&&sent.PayloadHash==null,
                    "The sender builds no ZIP until the receiver makes a choice.");
                var scanned=new List<int>();
                var comparison=friend.CompareIncoming(received,localOnly.Item1,(done,total,item)=>scanned.Add(done));
                Check(checks,scanned.SequenceEqual(new[]{0,1,2,3}),"The receiver reports all three physical files and scan completion.");
                Check(checks,comparison.Different.SequenceEqual(new[]{"diff"})&&
                    comparison.Missing.SequenceEqual(full?new string[0]:new[]{"miss"})&&comparison.Matching==(full?2:1)&&comparison.LocalOnly.SequenceEqual(new[]{"local-only"}),
                    "Real contents identify matching, missing and different mods.");
                if(full)
                    friend.CompareIncoming(received,report:(done,total,item)=>{throw new IOException("Full pack should not hash local files.");},full:true);
                var offerSource=sent.OfferSource;
                sent.OfferSource=null;host.SetPreparationState(null);
                if(!full){
                    received.SyncMode=1;
                    try{
                        Wait(()=>host.TransferStatus(sent).Recipients.Any(bar=>bar.Indeterminate&&bar.Finished&&bar.Caption.StartsWith(GeneralStyle.T("Receptor","Receiver"))),
                            "The host did not show indeterminate comparison progress.");
                        received.SyncProgress=new P2PSyncProgress{Done=1,Total=3,Item="mods/local-only.txt"};
                        Wait(()=>host.TransferStatus(sent).Recipients.Any(bar=>!bar.Indeterminate&&bar.Percent==33&&
                            bar.Caption.Contains("1/3")&&!bar.Caption.Contains("local-only")),
                            "The host did not receive the receiver's authenticated counts.");
                        checks.Add("The host displays the signed receiver comparison without a local file path.");
                    }finally{received.SyncProgress=null;received.SyncMode=0;}
                }
                friend.ChooseIncoming(received,full).GetAwaiter().GetResult();
                Wait(()=>sent.Recipients.Single().SyncChoicePhase=="choice_sent",
                    "The host did not receive the fast receiver choice.");
                Check(checks,sent.PayloadHash==null&&host.HasSyncChoice(sent),
                    "The host sees the confirmed choice before pack preparation, for both full and delta transfers.");
                Wait(()=>friend.TransferStatus(received).HostDecision==P2PService.HostSourceUnavailable,
                    "The receiver must see that the host lacks the source project.");
                Wait(()=>sent.ConnectedUtc!=null&&received.ConnectedUtc!=null,
                    "Both peers should record when the transport connects.");
                sent.OfferSource=offerSource;
                Wait(()=>received.Phase=="review","The receiver did not reach the version confirmation. "+sent.Error+" "+received.Error);
                Wait(()=>{
                    var status=friend.TransferStatus(received);
                    return status.HostDecision==P2PService.HostPreparing&&status.HostScan!=null&&
                        status.HostScan.Packing&&status.HostScan.Done==100&&status.HostScan.Total==100;
                },"The final authenticated packing status did not reach the receiver.");
                checks.Add("The receiver gets final packing progress even if the ZIP arrives first.");
                var packed=InstalledSnapshot.Read(zip,sent.PayloadHash,Catalog);
                Check(checks,packed.List.Mods.Count==3&&packed.Files.Single(file=>file.Path=="mods/same.txt").ReuseLocal==!full,
                    full?"The full option sends the complete pack.":"The delta keeps all records and reuses the matching file.");
                using(var archive=ZipFile.OpenRead(zip))
                    Check(checks,archive.Entries.Count==(full?4:3),"ZIP contains exactly the requested binary payloads.");
                install.Set();
                Wait(()=>received.Completed&&sent.Completed,"The comparison transfer did not complete. "+sent.Error+" "+received.Error);
                Check(checks,File.ReadAllText(different)=="host version"&&File.Exists(Safe.In(target,"mods/missing.txt"))&&File.GetLastWriteTimeUtc(same)==stamp&&File.ReadAllText(Safe.In(target,"mods/local-only.txt"))=="keep local",
                    "The receiver installs changes and preserves the existing identical file.");
                var receipt=friend.InstalledManifest(received);
                Check(checks,receipt.List.Mods.Count==3,"The installed receipt retains the complete mod list.");
                var destination=new GeneralModState{List=receipt.Project};
                GeneralProjectStore.BindReceivedVariants(destination,receipt,received.ReceiptId);
                Check(checks,destination.ManualUpdateMods.SequenceEqual(source.Item1.ManualUpdateMods),
                    "Both full and differential receives inherit the host's manual update preference, including with file reuse.");
                if(!full){
                    Wait(()=>received.ReceiptClosed&&sent.Recipients.All(item=>item.ReceiptClosed),
                        "The package receipt did not close before the manual diagnostic.");
                    friend.SendDiagnostic(received);
                    Wait(()=>host.ReceivedDiagnostics(sent).Any(report=>report.Phase=="manual"),
                        "The manual report did not arrive after the package receipt closed.");
                    checks.Add("A manual report reaches the same host after completed transport is unshared.");
                }
            }
        }
    }

    static void CyberpunkSync(string root,string helper,List<string> checks){
        FixedAsset unused;
        var catalog=OnlineTests.MakeCatalog(root,out unused);
        string source=OnlineTests.Fixture(root,"game-host"),target=OnlineTests.Fixture(root,"game-friend");
        string data=Safe.In(root,"cp-data"),hostData=Safe.In(root,"cp-source");
        var mods=GeneralModLibrary.Seed(catalog,new ModImportItem[0]);
        var state=new GeneralModState{Destination=source,List=mods};
        foreach(var file in catalog.Packages.SelectMany(mod=>mod.Files)){
            WriteSyncFile(source,file.Path,"test "+file.Path);
            WriteSyncFile(target,file.Path,"test "+file.Path);
        }
        string stale=catalog.Packages[1].Files[0].Path;
        WriteSyncFile(target,stale,"old version");
        const string outside="r6/scripts/Outside/one.reds",remove="archive/pc/mod/remove.archive",
            sidecar="archive/pc/mod/remove.archive.xl",keep="r6/tweaks/keep.yaml",baseFile="red4ext/plugins/NightCoop/preference.ini";
        WriteSyncFile(target,outside,"local version");
        const string empty="red4ext/plugins/stale-folder",sharedEmpty="red4ext/plugins/shared-empty",bundle="red4ext/plugins/stale-plugin";
        foreach(string path in new[]{remove,sidecar,keep,baseFile,bundle+"/mod.dll"})WriteSyncFile(target,path,path);
        const string cet="bin/x64/plugins/cyber_engine_tweaks/mods/";
        string hotline=cet+"NPCD_Hotline",stop=cet+"stopNCPD",sharedCet=cet+"shared";
        const string script="r6/scripts/NCPD_Hotline",oldShell="r6/scripts/OldShell";
        foreach(string path in new[]{hotline+"/init.lua",hotline+"/NPCD_Hotline.log",hotline+"/db.sqlite3",
            stop+"/stopNCPD.log",stop+"/db.sqlite3",script+"/nested/mod.reds",sharedCet+"/db.sqlite3"})
            WriteSyncFile(target,path,path);
        WriteSyncFile(target,sharedCet+"/init.lua","shared CET");
        Directory.CreateDirectory(Safe.In(target,hotline+"/nested/empty"));
        Directory.CreateDirectory(Safe.In(target,oldShell+"/nested"));
        Directory.CreateDirectory(Safe.In(target,empty));
        Directory.CreateDirectory(Safe.In(source,sharedEmpty));
        Directory.CreateDirectory(Safe.In(target,sharedEmpty));
        string hostPackage=Safe.In(root,"host-outside-mods.zip");
        using(var zip=ZipFile.Open(hostPackage,ZipArchiveMode.Create)){
            using(var writer=new StreamWriter(zip.CreateEntry(outside).Open()))writer.Write("host-only version");
            using(var writer=new StreamWriter(zip.CreateEntry(sharedCet+"/init.lua").Open()))writer.Write("shared CET");
        }
        new GeneralModInstaller(source,Path.Combine(hostData,"Instalacoes")).Install(hostPackage,"outside-mod",_=>{});
        string oldPackage=Safe.In(root,"old-receiver-mods.zip");
        var installer=new GeneralModInstaller(target,Path.Combine(data,"Instalacoes"));
        foreach(var mod in new[]{
            new[]{remove,sidecar},new[]{keep},new[]{bundle+"/mod.dll",hotline+"/init.lua",script+"/nested/mod.reds"}
        }){
            using(var zip=System.IO.Compression.ZipFile.Open(oldPackage,System.IO.Compression.ZipArchiveMode.Create))
                foreach(string path in mod)
                    using(var writer=new StreamWriter(zip.CreateEntry(path).Open()))writer.Write(path);
            installer.Install(oldPackage,Path.GetFileNameWithoutExtension(mod[0]),_=>{});
            File.Delete(oldPackage);
        }
        using(var host=Service(root,"cp-host",hostData,helper,catalog:catalog))
        using(var friend=Service(root,"cp-friend",data,helper,catalog:catalog)){
            host.SetPreparationState(state);
            friend.ChooseVersion=_=>true;
            var sent=host.BeginDeferred(state,new[]{"Extra"},true,compareBeforePack:true);
            var received=friend.Accept(host.Invitation(sent),target,true);
            ConnectTo(friend,host);
            Wait(()=>friend.HasSyncPreview(received),"Cyberpunk inventory did not reach the receiver. "+sent.Error);
            bool shown=false;
            friend.ChooseIncoming(received,false,review=>{
                shown=true;
                Check(checks,review.Different.Contains("Mod de teste")&&review.HostOutsideDifferences.SequenceEqual(new[]{outside}),
                    "Comparison identifies an older package file and a verified host file outside the preset.");
                Check(checks,review.Extras.Single(extra=>extra.Proven&&extra.Name=="remove").Files.Length==2&&
                    !review.Extras.Single(extra=>extra.Name=="stale-folder").Proven,
                    "Registered archive sidecars have proof; empty folders alone do not prove ownership.");
                Check(checks,review.Extras.Any(extra=>extra.Proven&&extra.Files.Length==3&&extra.Files.Any(file=>file.Path==hotline+"/init.lua"))&&
                    review.Extras.Where(extra=>extra.Name=="NPCD_Hotline"&&!extra.Proven).SelectMany(extra=>extra.Files).Any(file=>file.Path==hotline+"/db.sqlite3")&&
                    !review.Extras.Single(extra=>extra.Name=="stopNCPD").Proven&&
                    !review.Extras.Single(extra=>extra.Name=="OldShell").Proven&&!review.Extras.Any(extra=>extra.Name=="shared"),
                    "Runtime files and empty script shells remain unknown even beside a proven mod, while host state is protected.");
                bool blocked=false;
                try { friend.SubmitSyncChoice(review,false,Enumerable.Range(0,review.Extras.Length).ToArray()); }
                catch(IOException){blocked=true;}
                Check(checks,blocked&&!friend.HasSyncChoice(received),"An unfiltered select-all cannot authorize unknown files through the service.");
                return null;
            }).GetAwaiter().GetResult();
            Check(checks,shown&&!friend.HasSyncChoice(received)&&File.Exists(Safe.In(target,remove))&&sent.PayloadHash==null,
                "Closing the review makes no changes and sends no choice.");
            friend.ChooseIncoming(received,false,review=>Enumerable.Range(0,review.Extras.Length)
                .Where(index=>review.Extras[index].Proven&&!review.Extras[index].Files.Any(file=>file.Path==keep)).ToArray()).GetAwaiter().GetResult();
            Wait(()=> {
                if(received.Error!=null||sent.Error!=null)throw new IOException("Cyberpunk sync: "+received.Error+" "+sent.Error);
                return received.Completed&&sent.Completed;
            },"Selected Cyberpunk sync did not finish.");
            Check(checks,Directory.Exists(Safe.In(target,empty))&&!Directory.Exists(Safe.In(target,bundle))&&Directory.Exists(Safe.In(target,sharedEmpty)),
                "Only the empty ancestor of a removed registered file is pruned; unknown and shared folders remain.");
            Check(checks,!File.Exists(Safe.In(target,remove))&&!File.Exists(Safe.In(target,sidecar))&&File.Exists(Safe.In(target,keep))&&File.Exists(Safe.In(target,baseFile))&&
                File.ReadAllText(Safe.In(target,outside))=="local version"&&File.ReadAllText(Safe.In(target,stale))=="test "+stale,
                "Only checked extras are moved. Existing host files and unchecked mods stay while the approved version is updated.");
            Check(checks,!FixedInstaller.SyncInventoryEntry(stop+"/stopNCPD.log",Safe.Hash(Safe.In(target,sharedCet+"/db.sqlite3")))&&
                !FixedInstaller.SyncInventoryEntry(stop+"/db.sqlite3",Safe.Hash(Safe.In(target,sharedCet+"/db.sqlite3")))&&
                friend.InstalledManifest(received).Files.All(file=>!file.Path.EndsWith(".log")&&!file.Path.EndsWith(".sqlite3")),
                "CET runtime leftovers stay local and are never added to the transmitted mod inventory or package.");
            Check(checks,new[]{hotline,stop,oldShell}.All(path=>Directory.Exists(Safe.In(target,path)))&&
                !Directory.Exists(Safe.In(target,script))&&!File.Exists(Safe.In(target,hotline+"/init.lua"))&&
                File.Exists(Safe.In(target,hotline+"/db.sqlite3"))&&File.Exists(Safe.In(target,sharedCet+"/db.sqlite3")),
                "Only proven files move; generated logs/databases, unknown trees and unrelated empty subdirectories remain.");
            Check(checks,received.SyncLocalExtrasKept>1&&received.SyncHostFilesDifferent==1,"Known differences remain visible after installation.");
            using(var reopened=new P2PService(friend.Root,friend.Store,true)){
                var session=reopened.SnapshotSessions().Single(item=>item.Id==received.Id);
                var differences=reopened.ReadSyncDifferences(session);
                Check(checks,differences.Length>2&&differences.Any(item=>item.Kind=="kept"&&item.Mod=="keep"&&item.Path==keep)&&
                    differences.Any(item=>item.Kind=="different"&&item.Path==outside),
                    "Completed comparison keeps only unresolved paths and their origin across restarts.");
                string reportPath=Safe.In(reopened.PrivateFolder(session),session.Id+"-sync-differences.json");
                using(File.OpenRead(reportPath)){
                    reopened.DismissCompletedTransfer(session);
                    Check(checks,session.CleanupPending&&session.HistoryDismissed,"Locked private reports must be retried.");
                }
                session.NextCleanupUtc=DateTime.MinValue;
                reopened.CleanupCompletedTransfers();
                Check(checks,reopened.ReadSyncDifferences(session)==null,"Dismissing the transfer discards its local differences report.");
            }
            new FixedInstaller(catalog,target,true).Undo(_=>{});
            Check(checks,File.Exists(Safe.In(target,remove))&&File.Exists(Safe.In(target,sidecar))&&
                Directory.Exists(Safe.In(target,empty))&&File.Exists(Safe.In(target,bundle+"/mod.dll")),"The removal journal restores files and empty folders.");
            Check(checks,Directory.Exists(Safe.In(target,hotline+"/nested/empty"))&&
                File.ReadAllText(Safe.In(target,hotline+"/db.sqlite3"))==hotline+"/db.sqlite3"&&
                File.ReadAllText(Safe.In(target,stop+"/stopNCPD.log"))==stop+"/stopNCPD.log"&&
                File.Exists(Safe.In(target,script+"/nested/mod.reds"))&&Directory.Exists(Safe.In(target,oldShell+"/nested")),
                "Undo restores CET logs and database, scripts and nested empty directories.");
        }
    }

    internal static void RunClean(string parent,string helper){
        string root=OnlineTests.NestedRoot(parent,"clean-invite-");
        Directory.CreateDirectory(root);
        var checks=new List<string>();
        string report=Safe.In(root,"resultado-convite.json");
        try{
            MixedInvitation(root,helper,checks);
            CleanInvitation(root,helper,checks);
            InterruptedOffer(root,helper,checks);
            Safe.WriteJson(report,new{Passed=true,Tests=checks});
        }catch(Exception ex){
            Safe.WriteJson(report,new{Passed=false,Tests=checks,Error=ex.ToString()});
            throw;
        }
    }

    static void LateConflict(string parent,string helper,List<string> checks){
        string root=Directory.CreateDirectory(Safe.In(parent,"late")).FullName;
        var source=Source(root,"h","late.txt","host");
        var state=source.Item1;
        string target=Target(root,"r"),data=Safe.In(root,"data"),local=Safe.In(target,"mods/late.txt");
        using(var receiver=Service(root,"b",data,helper))
        using(var host=Service(root,"a",source.Item2,helper)){
            host.SetPreparationState(state);
            var sent=host.BeginDeferred(state,state.List.Mods.Select(m=>m.Id),true,compareBeforePack:true,modsOnly:true);
            var incoming=receiver.Accept(host.Invitation(sent),target,true,autoSyncOnClean:true);
            ConnectTo(receiver,host);
            Wait(()=>receiver.HasSyncChoice(incoming),"Missing clean-game consent.");
            File.WriteAllText(local,"local");
            Wait(()=>incoming.Error!=null&&incoming.Stage==null,"A new local file should require review.");
            Check(checks,incoming.ReceiveOptions.NeedsReview&&!incoming.Completed&&!incoming.SyncBackupAvailable&&
                File.ReadAllText(local)=="local","A late conflict stops installation without silently creating a backup. "+
                (incoming.ReceiveOptions.NeedsReview?"":"Expected review: "+incoming.Error));
            receiver.RetryInstalled(incoming,target,new P2PReceiveOptions{UseHostVersions=true,BackupUpdates=true});
            Wait(()=>{
                if(incoming.Error!=null||sent.Error!=null)throw new IOException(incoming.Error??sent.Error);
                return sent.Completed&&incoming.Completed;
            },"The reviewed replacement did not complete.");
            Check(checks,incoming.SyncBackupAvailable&&File.ReadAllText(local)=="host","Explicit consent backs up the late file.");
            var installer=new InstalledSnapshotInstaller(target,data,Catalog,true);
            installer.RestoreSyncBackup(incoming.ReceiptId);
            Check(checks,File.ReadAllText(local)=="local"&&!installer.HasSyncBackup(incoming.ReceiptId),
                "Restoring the late file consumes its backup.");
        }
    }

    static void MixedInvitation(string parent,string helper,List<string> checks){
        string root=Directory.CreateDirectory(Safe.In(parent,"mixed")).FullName;
        var source=Source(root,"old","old.txt","version 1");
        var state=source.Item1;
        foreach(string name in new[]{"good","bad","child","grandchild","busy","local","addon"})
            state.List.Mods.AddRange(Source(root,name,name+".txt",name,state.Destination,source.Item2).Item1.List.Mods);
        Action<string,string> require=(child,parentId)=>state.List.Mods.Single(m=>m.Id=="fixture-"+child)
            .Variants.Single().RequiredMods.Add("fixture-"+parentId);
        require("child","bad");require("grandchild","child");require("addon","local");
        File.WriteAllText(Safe.In(state.Destination,"mods/bad.txt"),"damaged");
        string target=Target(root,"r"),data=Safe.In(root,"data"),busy=Safe.In(target,"mods/local.txt");
        File.WriteAllText(busy,"preserve");
        File.WriteAllText(Safe.In(target,"mods/old.txt"),"version 2");
        using(var receiver=Service(root,"b",data,helper))
        using(var host=Service(root,"a",source.Item2,helper))
        using(var hostLock=File.Open(Safe.In(state.Destination,"mods/busy.txt"),FileMode.Open,FileAccess.Read,FileShare.None))
        using(var receiverLock=File.Open(busy,FileMode.Open,FileAccess.Read,FileShare.None)){
            host.SetPreparationState(state);
            var sent=host.BeginDeferred(state,state.List.Mods.Select(m=>m.Id),true,compareBeforePack:true,modsOnly:true);
            var incoming=receiver.Accept(host.Invitation(sent),target,true);
            ConnectTo(receiver,host);
            Wait(()=>{
                if(sent.Error!=null||incoming.Error!=null)throw new IOException(sent.Error??incoming.Error);
                return receiver.HasSyncPreview(incoming);
            },"Mixed preview not received.");
            receiver.ChooseIncoming(incoming,true,review=>{
                review.ReceiveOptions=new P2PReceiveOptions{UseHostVersions=true};
                return new int[0];
            }).GetAwaiter().GetResult();
            Wait(()=>{
                if(incoming.Error!=null||sent.Error!=null)throw new IOException(incoming.Error??sent.Error);
                return sent.Completed&&incoming.Completed;
            },"Mixed transfer did not complete.");
            var installed=new InstalledSnapshotInstaller(target,data,Catalog,true).ReadManifest(incoming.ReceiptId);
            Check(checks,new HashSet<string>(installed.UnverifiedMods).SetEquals(new[]{"fixture-bad","fixture-busy","fixture-child","fixture-grandchild"}),
                "The host skips damaged, unreadable and transitively dependent mods.");
            Check(checks,sent.ReceiverSkippedCount==2&&incoming.SkippedModNames.Length==6&&installed.List.Mods.Count==2&&
                installed.Project.Mods.Count==8&&state.List.Mods.Count==8&&!incoming.SyncBackupAvailable,
                "Both peers report partial sync. The catalog is complete and backup remains opt-in.");
            Check(checks,File.ReadAllText(Safe.In(target,"mods/old.txt"))=="version 1"&&
                File.ReadAllText(Safe.In(target,"mods/good.txt"))=="good"&&Directory.GetFiles(Safe.In(target,"mods")).Length==3,
                "The verified older version replaces the newer one and the independent mod is installed.");
        }
        Check(checks,File.ReadAllText(busy)=="preserve","The receiver's locked file was preserved.");
    }

    static void InterruptedOffer(string parent,string helper,List<string> checks){
        string root=Directory.CreateDirectory(Safe.In(parent,"resume")).FullName;
        var source=Source(root,"h","ping.txt","ping");
        var state=source.Item1;
        string original=Safe.In(state.Destination,"mods/ping.txt"),target=Target(root,"r");
        string id,hash;
        using(var receiver=Service(root,"b",Safe.In(root,"data"),helper)){
            using(var host=Service(root,"a",source.Item2,helper)){
                host.SetPreparationState(state);
                File.WriteAllText(original,"invalid");
                var sent=host.BeginDeferred(state,state.List.Mods.Select(m=>m.Id),true,compareBeforePack:true,modsOnly:true);
                id=sent.Id;
                var incoming=receiver.Accept(host.Invitation(sent),target,true);
                host.ArmConnectionDiagnostic(id,true);
                receiver.ArmConnectionDiagnostic(id,false);
                ConnectTo(receiver,host);
                Wait(()=>sent.Error!=null&&receiver.TransferStatus(incoming).HostDecision==P2PService.HostPreparationFailed,
                    "A failed preparation did not reach the other side.");
                Wait(()=>host.GetConnectionDiagnostic(id).Phase==P2PService.HostPreparationFailed&&
                    receiver.GetConnectionDiagnostic(id).Phase==P2PService.HostPreparationFailed,
                    "A previous connection approval hid the preparation failure in diagnostics.");
                receiver.SendDiagnostic(incoming);
                Wait(()=>host.ReceivedDiagnostics(sent).Any(report=>report.Phase==P2PService.HostPreparationFailed),
                    "A manual diagnostic lost the failed preparation stage in transit.");
                Check(checks,!receiver.HasSyncPreview(incoming)&&!receiver.HasSyncChoice(incoming)&&incoming.PayloadHash==null,
                    "Preparation failure reaches the receiver without a phantom download.");
                File.WriteAllText(original,"ping");
                host.RetryPreparation(sent);
                Wait(()=>receiver.HasSyncPreview(incoming),"Retry did not publish a preview on the original connection.");
                Wait(()=>host.GetConnectionDiagnostic(id).Phase==P2PService.HostApproved&&
                    receiver.GetConnectionDiagnostic(id).Phase=="connected","Diagnostics are stale after retry.");
                Check(checks,sent.Error==null,"Both peers report preparation failure and recovery on the original invitation.");
                // Leave the receiver connected but do not consume the package until after recovery.
                lock(incoming)incoming.AutoInstall=false;
                receiver.ChooseIncoming(incoming,true).GetAwaiter().GetResult();
                Wait(()=>host.DeferredPrepared(sent)&&sent.Stage==null,"Retry did not finish preparing the text file.");
                Wait(()=>{
                    var status=receiver.TransferStatus(incoming);
                    return status.PackIndexed&&status.Percent==99;
                },"An indexed ZIP without a consumed ready message did not expose download progress.");
                receiver.Pause(incoming);
                Check(checks,incoming.Paused&&incoming.PayloadHash==null&&incoming.Size==0&&incoming.ReceiptId==null,
                    "Early progress allows pausing but never authorizes installation.");
                receiver.Pause(incoming);
                hash=sent.PayloadHash;
                Check(checks,receiver.SnapshotSessions().Single()==incoming&&host.HasSyncChoice(sent),
                    "The receiver can continue on the same invitation after the host retries.");
            }
            using(var host=Service(root,"a",source.Item2,helper,false)){
                var sent=host.SnapshotSessions().Single();
                var incoming=receiver.SnapshotSessions().Single();
                // Recreate the exact on-disk state just after Save() but before the ZIP rename.
                var zip=Safe.In(host.Folder(sent),"pack.zip");
                File.Delete(Safe.In(host.Folder(sent),"ready.json"));
                File.Move(zip,zip+".part");
                host.SetPreparationState(state);
                host.Start(_=>{},helper);
                ConnectTo(receiver,host);
                Wait(()=>host.DeferredPrepared(sent)||sent.Error!=null,"The interrupted ZIP was not recovered.");
                Check(checks,sent.Error==null&&sent.Id==id&&Safe.Hash(zip)==hash&&!File.Exists(zip+".part"),
                    "Restart verifies and promotes the partial ZIP under the original invitation. "+sent.Error);
                receiver.RetryInstalled(incoming,target);
                Wait(()=>sent.Completed&&incoming.Completed,"The sender did not receive the installation receipt after recovery.");
                Check(checks,incoming.PayloadHash==hash&&File.ReadAllText(Safe.In(target,"mods/ping.txt"))=="ping"&&
                    sent.Recipients.Single().Phase=="installed","A restarted host and receiver finish with the same text and receipt.");
            }
        }
    }

    static void CleanInvitation(string parent,string helper,List<string> checks){
        string root=Safe.In(parent,"clean");
        Directory.CreateDirectory(root);
        HashSet<string> missing;
        var catalog=GeneralP2PWanTests.Catalog(root,out missing,null);
        var source=OnlineTests.Fixture(root,"h");
        // A clean receiver can have a newer game than the catalog and host.
        var target=OnlineTests.Fixture(root,"r",true);
        FixedData.ValidateGame(target,new FixedMod[0],catalog.GameFileVersion);
        var data=Safe.In(root,"rd");
        var state=new GeneralModState{Destination=source,TemplateId=GeneralProjectStore.CyberpunkTemplate,
            List=GeneralModLibrary.Seed(catalog,new ModImportItem[0]),SelectedPreset="all",ProjectName="Coop"};
        var preset=GeneralPresetProfiles.Selected(state);
        var originalIds=preset.ModIds.ToArray();
        var installed=catalog.Packages.Where(mod=>!missing.Contains(mod.Id)).ToArray();
        foreach(var file in installed.SelectMany(mod=>mod.Files))
            WriteSyncFile(source,file.Path,"test "+file.Path);
        var saved=new GeneralProjectStore(Safe.In(root,"library"));
        using(var host=Service(root,"sh",Safe.In(root,"hd"),helper,catalog:catalog))
        using(var receiver=Service(root,"sr",data,helper,catalog:catalog)){
            host.SetPreparationState(state);
            var corruptFile=catalog.Packages.Single(m=>m.Id=="fixture-1").Files.Single();
            string damaged=Safe.In(source,corruptFile.Path);
            var original=File.ReadAllBytes(damaged);
            try{
                File.WriteAllText(damaged,"damaged");
                var reviewSession=new P2PSession{ModsOnly=true};
                var mixed=host.InspectForTransfer(reviewSession,review=>InstalledSnapshot.Inspect(state,originalIds,
                    catalog,Safe.In(root,"hd"),false,true,skipProblem:review,requireInstalledDependencies:true));
                mixed.ModsOnly=true;
                InstalledSnapshot.Validate(mixed,catalog);
                Check(checks,mixed.List.Mods.Count==175&&mixed.UnverifiedMods.SequenceEqual(new[]{"fixture-1"})&&
                    mixed.Project.Mods.Count==179,"A corrupt official mod is distinguished from three absent entries without blocking the other 175.");
            }finally{File.WriteAllBytes(damaged,original);}
            receiver.RegisterProject=session=>{saved.CreateReceived(session,data,catalog);return true;};
            receiver.ChooseVersion=diff=>{throw new IOException("Unexpected version prompt");};
            receiver.ChooseUpdates=count=>{throw new IOException("Unexpected backup prompt");};
            var sent=host.BeginDeferred(state,originalIds,true,preset.Id,true,true,true);
            var incoming=receiver.Accept(host.Invitation(sent),target,true,autoSyncOnClean:true);
            ConnectTo(receiver,host);
            Wait(()=>{
                var error=sent.Error??incoming.Error??incoming.ProjectError;
                if(error!=null)throw new IOException(error);
                return incoming.ListImported&&sent.Completed;
            },"Clean invitation did not finish automatically.");
            var manifest=receiver.InstalledManifest(incoming);
            var actual=new HashSet<string>(manifest.List.Mods.Select(mod=>mod.Id),StringComparer.Ordinal);
            Check(checks,originalIds.Length==179&&actual.Count==176&&actual.SetEquals(installed.Select(mod=>mod.Id))&&
                incoming.ModsOutsidePack==3,"A clean receiver automatically installs all 176 installed mods from a 179-item preset.");
            Check(checks,manifest.Files.All(file=>!file.ReuseLocal)&&installed.SelectMany(mod=>mod.Files)
                .All(file=>Safe.Hash(Safe.In(target,file.Path))==file.Sha256)&&
                catalog.Packages.Where(mod=>missing.Contains(mod.Id)).SelectMany(mod=>mod.Files)
                .All(file=>!File.Exists(Safe.In(target,file.Path))),"All delivered files match the host and absent mods stay absent.");
            var imported=saved.Load(saved.Read().Projects.Single(),true);
            Check(checks,imported.SelectedPreset==preset.Id&&preset.ModIds.SequenceEqual(originalIds)&&
                imported.List.Presets.Single(item=>item.Id==preset.Id).ModIds.SequenceEqual(originalIds)&&
                imported.List.Presets.Count==state.List.Presets.Count,"The original preset and its catalog survive without a new preset.");
            var second=host.BeginDeferred(state,originalIds,true,preset.Id,true,true,true);
            var repeat=receiver.Accept(host.Invitation(second),target,true,autoSyncOnClean:true);
            Wait(()=>{
                if(second.Error!=null||repeat.Error!=null)throw new IOException(second.Error??repeat.Error);
                return receiver.HasSyncPreview(repeat)&&!repeat.AutoSyncOnClean&&repeat.SyncMode==0;
            },"The second invitation did not finish its comparison.");
            Check(checks,!receiver.HasSyncChoice(repeat)&&!repeat.Completed&&second.PayloadHash==null,
                "An existing installation waits for review before any replacement.");
        }
    }

    static void DirtyModsOnly(string parent,string helper,List<string> checks){
        string root=Safe.In(parent,"dirty");
        Directory.CreateDirectory(root);
        string hostGame=OnlineTests.Fixture(root,"h"),receiverGame=OnlineTests.Fixture(root,"r");
        string hostData=Safe.In(root,"hd"),receiverData=Safe.In(root,"rd");
        const string cet="bin/x64/plugins/cyber_engine_tweaks/mods/Shared/";
        const string script=cet+"init.lua",registeredOld=cet+"removed-in-v2.lua";
        const string unknown=cet+"loose.lua",settings=cet+"settings.lua",receiverOnly="archive/pc/mod/receiver-only.archive";
        const string same="archive/pc/mod/shared-loose.archive",different="archive/pc/mod/other-build.archive";
        const string save=cet+"saves/checkpoint.sav",profile=cet+"profiles/custom.lua";
        const string required="r6/scripts/Shared/support.reds";
        const string overlap="r6/scripts/Shared/other.reds";

        Func<string,string,string,Dictionary<string,string>,GeneralModState> installRelease=(game,data,version,files)=>{
            string url="https://github.com/example/coop-fixture/releases/download/v"+version+"/CoopFixture-"+version+".zip";
            var mod=new GeneralModEntry{Id="shared",Name="Shared",DefaultVariant="main",
                Variants=new List<GeneralModVariant>{new GeneralModVariant{Id="main",Name="Main",Sources=new List<string>{url}}}};
            string archive=Safe.In(root,Guid.NewGuid().ToString("N")+".zip");
            using(var zip=ZipFile.Open(archive,ZipArchiveMode.Create)){
                foreach(var file in files)
                    using(var writer=new StreamWriter(zip.CreateEntry(file.Key).Open()))writer.Write(file.Value);
            }
            new GeneralModInstaller(game,Safe.In(data,"Instalacoes")).Install(archive,P2PPack.Slot(mod,mod.Variants.Single(),0),_=>{});
            var state=new GeneralModState{Destination=game};
            state.List.Mods.Add(mod);
            var library=new GeneralModLibrary(Safe.In(data,"lista.json"));
            library.Save(state);
            return state;
        };
        var hostState=installRelease(hostGame,hostData,"2.0.0",
            new Dictionary<string,string>{{script,"return 2"},{required,"module Shared"},{overlap,"module Host"}});
        installRelease(receiverGame,receiverData,"1.0.0",new Dictionary<string,string>{{script,"return 1"}});
        WriteSyncFile(receiverGame,overlap,"module Receiver");
        WriteSyncFile(receiverGame,unknown,"return true");
        WriteSyncFile(receiverGame,settings,"return { local_value = 7 }");
        WriteSyncFile(receiverGame,receiverOnly,"receiver-only mod");
        WriteSyncFile(hostGame,"archive/pc/mod/host-only.archive","host-only mod");
        WriteSyncFile(hostGame,same,"same outside package");
        WriteSyncFile(receiverGame,same,"same outside package");
        WriteSyncFile(hostGame,different,"host file");
        WriteSyncFile(receiverGame,different,"receiver file");
        const string lockedHost="archive/pc/mod/busy-host.archive",lockedReceiver="archive/pc/mod/busy-receiver.archive";
        foreach(string game in new[]{hostGame,receiverGame}){
            WriteSyncFile(game,lockedHost,"same host extra");
            WriteSyncFile(game,lockedReceiver,"same receiver extra");
        }
        WriteSyncFile(receiverGame,save,"local save");
        WriteSyncFile(receiverGame,profile,"return { local_value = 42 }");
        string blockedGame=OnlineTests.Fixture(root,"b"),blockedData=Safe.In(root,"bd");
        var blockedState=installRelease(blockedGame,blockedData,"1.0.0",
            new Dictionary<string,string>{{script,"return 1"},{registeredOld,"return 'old'" }});
        string oldPack=Safe.In(root,"old.zip");
        InstalledSnapshot.Create(oldPack,blockedState,new[]{"shared"},Catalog,blockedData,false,_=>{},allowMissing:true);
        var installer=new InstalledSnapshotInstaller(blockedGame,blockedData,Catalog,true);
        installer.Install(oldPack,Safe.Hash(oldPack),_=>{});

        using(var host=Service(root,"dh",hostData,helper))
        using(var receiver=Service(root,"dr",receiverData,helper))
        using(var blocked=Service(root,"db",blockedData,helper)){
            P2PSession accepted;
            using(File.Open(Safe.In(hostGame,lockedHost),FileMode.Open,FileAccess.Read,FileShare.None))
            using(File.Open(Safe.In(receiverGame,lockedReceiver),FileMode.Open,FileAccess.Read,FileShare.None)){
            var sent=host.BeginDeferred(hostState,new[]{"shared"},true,compareBeforePack:true,modsOnly:true);
            accepted=receiver.Accept(host.Invitation(sent),receiverGame,true);
            ConnectTo(receiver,host);
            Wait(()=>receiver.HasSyncPreview(accepted)||sent.Error!=null,"Missing dirty recipient preview.");
            Check(checks,sent.Error==null,"The host's files pass the installed-mod comparison.");
            receiver.ChooseIncoming(accepted,false,review=>{
                Check(checks,review.Different.Contains("Shared")&&review.GeneratedConfigs.Length==0&&
                    !review.Extras.Single(extra=>extra.HostOnlyCount==1).CanBackup&&
                    review.Extras.Single(extra=>extra.Files.Any(file=>file.Path==receiverOnly)).CanBackup&&
                    !review.Extras.Single(extra=>extra.Files.Any(file=>file.Path==unknown)).CanBackup&&
                    review.Extras.Single(extra=>extra.Files.Any(file=>file.Path==different)).Different&&
                    !review.Extras.SelectMany(extra=>extra.Files).Any(file=>new[]{same,settings,save,profile}.Contains(file.Path)),
                    "The comparison distinguishes an older release, receiver-only files, read-only conflicts, matching extras and private files.");
                Check(checks,new[]{lockedHost,lockedReceiver}.All(path=>review.Extras.Any(extra=>
                    extra.Unverified&&!extra.CanBackup&&!extra.Different&&extra.Files.Any(file=>file.Path==path))),
                    "Locked archives on either PC stay visible without granting backup or claiming a content mismatch.");
                review.ReceiveOptions=new P2PReceiveOptions{UseHostVersions=true,BackupUpdates=true};
                return new int[0];
            }).GetAwaiter().GetResult();
            Wait(()=>sent.Completed||accepted.Error!=null||sent.Error!=null,"Dirty recipient transfer did not finish.");
            if(accepted.Error!=null||sent.Error!=null)throw new IOException(accepted.Error??sent.Error);
            var remaining=receiver.ReadSyncDifferences(accepted);
            Check(checks,new[]{lockedHost,lockedReceiver}.All(path=>remaining.Any(item=>item.Kind=="unverified"&&item.Path==path)),
                "The transfer completes with both unreadable extras reported after installation.");
            var incoming=receiver.InstalledManifest(accepted);
            Check(checks,accepted.Completed&&sent.Completed&&incoming.Files.Count==3&&incoming.Files.All(file=>
                Safe.Hash(Safe.In(receiverGame,file.Path))==Safe.Hash(Safe.In(hostGame,file.Path))),
                "The recognized older version is replaced and the missing installed file arrives.");
            }
            Check(checks,new[]{lockedHost,lockedReceiver}.All(path=>Safe.Hash(Safe.In(receiverGame,path))==Safe.Hash(Safe.In(hostGame,path))),
                "The two unreadable archives remain untouched.");
            Check(checks,File.ReadAllText(Safe.In(receiverGame,settings))=="return { local_value = 7 }"&&
                File.ReadAllText(Safe.In(receiverGame,unknown))=="return true"&&File.Exists(Safe.In(receiverGame,receiverOnly))&&
                FixedInstaller.SyncInventoryEntry(unknown,Safe.Hash(Safe.In(receiverGame,unknown)))&&
                FixedInstaller.SyncInventoryEntry(receiverOnly,Safe.Hash(Safe.In(receiverGame,receiverOnly))),
                "Local settings remain, and extra loadable files can still cause differences even after a successful transfer.");
            var receiverInstaller=new InstalledSnapshotInstaller(receiverGame,receiverData,Catalog,true);
            Check(checks,accepted.SyncBackupAvailable&&receiverInstaller.SyncBackups().Single().Item1==accepted.ReceiptId,
                "One local backup covers known upgrades and unresolved same-path conflicts after transport cleanup.");
            WriteSyncFile(receiverGame,overlap,"module LaterEdit");
            bool refusal=false;
            try{receiverInstaller.RestoreSyncBackup(accepted.ReceiptId);}catch(IOException){refusal=true;}
            Check(checks,refusal&&File.ReadAllText(Safe.In(receiverGame,script))=="return 2",
                "A file edited after receiving blocks restore without first modifying other files.");
            WriteSyncFile(receiverGame,overlap,"module Host");
            receiverInstaller.RestoreSyncBackup(accepted.ReceiptId);
            receiver.MarkSyncBackupRestored(accepted.ReceiptId);
            Check(checks,!accepted.SyncBackupAvailable&&!receiverInstaller.SyncBackups().Any()&&
                File.ReadAllText(Safe.In(receiverGame,script))=="return 1"&&
                File.ReadAllText(Safe.In(receiverGame,overlap))=="module Receiver"&&File.Exists(Safe.In(receiverGame,required)),
                "Restore returns only the two replaced files and keeps the newly installed file.");

            var cleanup=host.BeginDeferred(hostState,new[]{"shared"},true,compareBeforePack:true,modsOnly:true);
            var backup=receiver.Accept(host.Invitation(cleanup),receiverGame,true);
            ConnectTo(receiver,host);
            Wait(()=>receiver.HasSyncPreview(backup)||cleanup.Error!=null,"Missing backup preview.");
            receiver.ChooseIncoming(backup,true,review=>{
                int selectable=Array.FindIndex(review.Extras,extra=>extra.Files.Any(file=>file.Path==receiverOnly));
                int protectedIndex=Array.FindIndex(review.Extras,extra=>extra.Files.Any(file=>file.Path==unknown));
                bool rejected=false;
                try{receiver.SubmitSyncChoice(review,true,new[]{protectedIndex});}catch(IOException){rejected=true;}
                Check(checks,rejected&&selectable>=0&&review.Extras[selectable].CanBackup&&File.Exists(Safe.In(receiverGame,receiverOnly)),
                    "Full receive offers a backup before writing and rejects selection of a protected extra.");
                review.ReceiveOptions=new P2PReceiveOptions{UseHostVersions=true};
                return new[]{selectable};
            }).GetAwaiter().GetResult();
            Wait(()=>cleanup.Completed||backup.Error!=null||cleanup.Error!=null,"The selected backup did not finish.");
            if(backup.Error!=null||cleanup.Error!=null)throw new IOException(backup.Error??cleanup.Error);
            Check(checks,backup.Completed&&!backup.SyncBackupAvailable&&!receiverInstaller.SyncBackups().Any()&&
                File.ReadAllText(Safe.In(receiverGame,overlap))=="module Host"&&!File.Exists(Safe.In(receiverGame,receiverOnly))&&
                File.ReadAllText(Safe.In(receiverGame,save))=="local save"&&
                File.ReadAllText(Safe.In(receiverGame,profile))=="return { local_value = 42 }"&&
                File.ReadAllText(Safe.In(receiverGame,settings))=="return { local_value = 7 }"&&
                File.Exists(Safe.In(receiverGame,same))&&
                File.ReadAllText(Safe.In(receiverGame,different))=="receiver file",
                "Only the checked extra is backed up; saves, presets, settings and shared/existing conflicts stay untouched.");
            var differences=receiver.ReadSyncDifferences(backup);
            Check(checks,backup.SyncHostFilesDifferent==1&&differences.Any(item=>item.Kind=="missing"&&item.Mod=="NightCoop"),
                "A file only on the host remains visible as a divergence without sharing its path.");
            Check(checks,differences.Any(item=>item.Path==unknown)&&differences.Any(item=>item.Path==different)&&
                !differences.Any(item=>item.Path==receiverOnly)&&backup.SyncLocalExtrasKept==2,
                "The receiver can see the remaining paths after completion.");
            new FixedInstaller(Catalog,receiverGame,true).Undo(_=>{});
            Check(checks,File.ReadAllText(Safe.In(receiverGame,receiverOnly))=="receiver-only mod",
                "The existing undo restores the chosen extra byte for byte.");

            var retry=host.BeginDeferred(hostState,new[]{"shared"},true,compareBeforePack:true,modsOnly:true);
            var declined=blocked.Accept(host.Invitation(retry),blockedGame,true);
            ConnectTo(blocked,host);
            Wait(()=>blocked.HasSyncPreview(declined)||retry.Error!=null,"Missing obsolete-file recipient preview.");
            blocked.ChooseIncoming(declined,false,review=>{
                review.ReceiveOptions=new P2PReceiveOptions{UpdateKnown=true,BackupUpdates=true};
                return new int[0];
            }).GetAwaiter().GetResult();
            Wait(()=>declined.Error!=null||declined.Completed||retry.Error!=null,"The old-file conflict was not reported.");
            Check(checks,declined.Error!=null&&!declined.Completed&&!retry.Completed&&
                declined.Error.Contains(registeredOld)&&
                File.ReadAllText(Safe.In(blockedGame,script))=="return 1"&&
                File.Exists(Safe.In(blockedGame,registeredOld))&&!File.Exists(Safe.In(blockedGame,required)),
                "An obsolete file still owned by the old receipt blocks completion before replacing any files.");
        }
    }

    internal static void RunInstalledPreset(string parent,string helper,string libraryRoot,string expectedIdsFile,string priorFixture=null){
        string root=OnlineTests.NestedRoot(parent,"installed-preset-");
        Directory.CreateDirectory(root);
        string report=Path.Combine(root,"resultado-preset-instalado.json");
        var checks=new List<string>();
        try{
            var catalog=FixedData.Load();
            var library=new GeneralProjectStore(libraryRoot);
            var project=library.Read(true).Projects.Single(item=>item.TemplateId==GeneralProjectStore.CyberpunkTemplate);
            var state=library.Load(project,true);
            var seed=GeneralModLibrary.Seed(catalog,new ModImportItem[0]);
            GeneralModLibrary.RestoreKnownMappings(state.List,seed);
            GeneralModLibrary.MergeBuiltInEntries(state,seed);
            GeneralPresetProfiles.Project(state);
            var preset=GeneralPresetProfiles.Selected(state);
            var expected=new HashSet<string>(File.ReadAllLines(expectedIdsFile),StringComparer.Ordinal);
            Check(checks,expected.Count>0&&expected.IsSubsetOf(preset.ModIds),"The independent reference belongs to the active preset.");
            string game=priorFixture==null?OnlineTests.Fixture(root,"g"):Safe.In(priorFixture,"g");
            string data=Path.Combine(root,"d");
            var oldFiles=priorFixture==null?new Dictionary<string,string>():
                Safe.Json.Deserialize<Dictionary<string,string>>(File.ReadAllText(Safe.In(priorFixture,"old-files.json")));
            var absentFiles=priorFixture==null?new string[0]:File.ReadAllLines(Safe.In(priorFixture,"missing-files.txt"));
            if(priorFixture!=null){
                new InstalledSnapshotInstaller(game,data,catalog,true);
                Check(checks,FixedData.GameBuild(game)==catalog.GameFileVersion,
                    "The isolated recipient has the same game build metadata as the host catalog.");
                Check(checks,File.Exists(Safe.In(game,".fixture-only"))&&oldFiles.Count>1&&absentFiles.Length>0,
                    "The recipient is an isolated previous installation with older files and missing installed files.");
                Check(checks,oldFiles.All(item=>Safe.Hash(Safe.In(game,item.Key))==item.Value)&&
                    absentFiles.All(file=>!File.Exists(Safe.In(game,file))),"The receiver starts with the verified old hashes and missing files.");
            }
            var saved=new GeneralProjectStore(Path.Combine(root,"library"));
            using(var host=new P2PService(Path.Combine(root,"h"),Path.Combine(root,"hs"),true))
            using(var receiver=Service(root,"r",data,helper,catalog:catalog)){
                host.EnableInstalledReceive(catalog,library.DataPath(project),false);
                host.Start(_=>{},helper);host.SetPreparationState(state);
                receiver.RegisterProject=session=>{saved.CreateReceived(session,data,catalog);return true;};
                var sent=host.BeginDeferred(state,preset.ModIds,true,preset.Id,true,true,true);
                if(priorFixture!=null){
                    var expired=host.BeginDeferred(state,preset.ModIds,true,preset.Id,true,true,true);
                    string previousCode=host.Invitation(expired);
                    host.CancelSend(expired);
                    var previous=receiver.Accept(previousCode,game,true);
                    ConnectTo(receiver,host);ConnectTo(host,receiver);
                    Wait(()=>host.UnmatchedInvitationId==P2PService.DiagnosticId(expired.Id),
                        "A known peer could not reconnect on the old invitation.");
                    Check(checks,expired.PayloadHash==null&&!receiver.TransferStatus(previous).Accepted,
                        "An obsolete invitation cannot initiate transport.");
                    receiver.PreserveInterrupted(previous);
                }
                var got=receiver.Accept(host.Invitation(sent),game,true);
                if(priorFixture==null){ConnectTo(receiver,host);ConnectTo(host,receiver);}
                Action<Func<bool>> wait=done=>{
                    var timer=Stopwatch.StartNew();
                    while(!done()){
                        string error=sent.Error??got.Error??got.ProjectError;
                        if(error!=null)throw new IOException(error);
                        if(timer.Elapsed.TotalMinutes>20)throw new IOException("Timeout: "+sent.Stage+" / "+got.Phase);
                        Thread.Sleep(300);
                    }
                };
                wait(()=>receiver.HasSyncPreview(got));
                receiver.ChooseIncoming(got,priorFixture==null,comparison=>{
                    Check(checks,comparison.ModsOnly&&comparison.GeneratedConfigs.Length==0,"No generated settings were offered.");
                    comparison.ReceiveOptions=new P2PReceiveOptions{UseHostVersions=true,BackupUpdates=true};
                    return new int[0];
                }).GetAwaiter().GetResult();
                wait(()=>got.ListImported&&sent.Completed);
                var manifest=receiver.InstalledManifest(got);
                var imported=saved.Load(saved.Read().Projects.Single(),true);
                var actual=new HashSet<string>(manifest.List.Mods.Select(mod=>mod.Id),StringComparer.Ordinal);
                Check(checks,actual.SetEquals(expected),"All expected installed mod IDs arrived.");
                Check(checks,manifest.Files.All(file=>file.Kind=="file"&&!file.Generated&&
                    Safe.Hash(Safe.In(game,file.Path))==file.Sha256),"Every installed file matches the verified host package.");
                Check(checks,manifest.List.Mods.All(mod=>imported.List.Mods.Any(item=>item.Id==mod.Id)&&
                    imported.SnapshotReceipts[mod.Id+"/"+mod.DefaultVariant]==got.ReceiptId),"All received mods are registered with their installed variant.");
                Check(checks,imported.SelectedPreset==preset.Id&&expected.All(id=>
                    imported.ManualUpdateMods.Contains(id)==state.ManualUpdateMods.Contains(id)),"Preset selection and update preferences match.");
                Check(checks,new HashSet<string>(imported.List.Presets.Select(p=>p.Id),StringComparer.Ordinal).SetEquals(state.List.Presets.Select(p=>p.Id))&&
                    imported.List.Presets.All(p=>new HashSet<string>(p.ModIds,StringComparer.Ordinal).SetEquals(state.List.Presets.Single(sourcePreset=>sourcePreset.Id==p.Id).ModIds)),
                    "Every preset and its membership are present in the received project.");
                var downloaded=manifest.Files.Where(file=>!file.ReuseLocal).ToArray();
                int restored=0;
                if(priorFixture!=null){
                    Check(checks,host.UnmatchedInvitationId==null&&sent.Recipients.Length==1,
                        "The same peer completed the new invitation without reconfiguring its route.");
                    Check(checks,downloaded.All(file=>file.Owners.Any(owner=>expected.Contains(owner.Split('/')[0])))&&
                        absentFiles.All(path=>downloaded.Any(file=>file.Path==path))&&
                        oldFiles.Keys.All(path=>downloaded.Any(file=>file.Path==path)),
                        "The payload includes changed and missing files from the chosen preset.");
                    var installer=new InstalledSnapshotInstaller(game,data,catalog,true);
                    var backup=installer.SyncBackups().Single();
                    Check(checks,got.SyncBackupAvailable&&backup.Item1==got.ReceiptId,"One restorable backup survived transport cleanup.");
                    installer.RestoreSyncBackup(got.ReceiptId);
                    Check(checks,oldFiles.All(item=>Safe.Hash(Safe.In(game,item.Key))==item.Value)&&
                        manifest.Files.Where(file=>!oldFiles.ContainsKey(file.Path))
                            .All(file=>Safe.Hash(Safe.In(game,file.Path))==file.Sha256),
                        "Restore reverts exactly the old files and keeps every other file, including newly installed files.");
                    restored=oldFiles.Count;
                }
                Safe.WriteJson(report,new{Passed=true,Mods=actual.Count,Files=manifest.Files.Count,Presets=imported.List.Presets.Select(p=>p.Name),
                    DownloadedFiles=downloaded.Length,DownloadedBytes=downloaded.Sum(file=>file.Size),Restored=restored,NewFiles=absentFiles.Length,Tests=checks});
            }
        }catch(Exception ex){Safe.WriteJson(report,new{Passed=false,Tests=checks,Error=ex.ToString()});throw;}
    }

    internal static void RunExact(string parent,string helper){
        string root=OnlineTests.NestedRoot(parent,"exact-");Directory.CreateDirectory(root);
        string result=Path.Combine(root,"resultado-p2p-exact.json");
        var checks=new List<string>();
        try{
            FixedAsset unused;
            var catalog=OnlineTests.MakeCatalog(root,out unused);
            const string settingsFolder="bin/x64/plugins/cyber_engine_tweaks/mods/Flight/";
            const string settings=settingsFolder+"settings.lua", json=settingsFolder+"options.json";
            string anchor=settingsFolder+"init.lua";
            byte[] anchorBytes=Encoding.UTF8.GetBytes("test "+anchor);
            catalog.Packages.Single(mod=>mod.Id=="Extra").Files.Add(new FixedFile{
                Asset="a0",Entry=anchor,Path=anchor,Sha256=InstalledSnapshot.Hash(anchorBytes),Size=anchorBytes.Length});
            string from=OnlineTests.Fixture(root,"a"),to=OnlineTests.Fixture(root,"b");
            var state=new GeneralModState{Destination=from,List=GeneralModLibrary.Seed(catalog,new ModImportItem[0]),TemplateId=GeneralProjectStore.CyberpunkTemplate};
            state.ManualUpdateMods.Add("Extra");
            foreach(var file in catalog.Packages.SelectMany(mod=>mod.Files)){
                WriteSyncFile(from,file.Path,"test "+file.Path);
                WriteSyncFile(to,file.Path,"test "+file.Path);
            }
            string pinned=catalog.Packages.Single(mod=>mod.Id=="Extra").Files.First().Path;
            const string unknown="archive/pc/mod/unregistered.archive";
            const string extraAsi="bin/x64/plugins/foreign.asi";
            WriteSyncFile(from,settings,"return { sensitivity = 2 }");
            WriteSyncFile(from,json,"{\"speed\":2}");
            WriteSyncFile(from,"bin/x64/plugins/cyber_engine_tweaks/mods/Flight/README.md","documentation");
            WriteSyncFile(from,"red4ext/plugins/Core/Persistent/cache.dat","auxiliary data");
            WriteSyncFile(from,"red4ext/plugins/City/locations.ncl","auxiliary locations");
            const string hostShell="mods/LegacyCollection",receiverShell="r6/tweaks/LegacyVehicle";
            Directory.CreateDirectory(Safe.In(from,hostShell+"/nested/empty"));
            var dll=FixedData.Load().Packages.SelectMany(item=>item.Files).First(NightCoopRelease.IsUpgradeTarget);
            var modernFiles=new[]{new InstalledSnapshotFile{Path=dll.Path,Sha256=dll.Sha256,Size=dll.Size}};
            Check(checks,new FixedInstaller(catalog,from,true).OutsideGroupFolders(modernFiles,null,()=>{}).Count==0,
                "The verified mods_true_list build ignores empty mod groups while unknown builds keep the historical comparison.");
            using(var host=Service(root,"h",Path.Combine(root,"dh"),helper,catalog:catalog))
            using(var friend=Service(root,"f",Path.Combine(root,"df"),helper,catalog:catalog)){
                host.SetPreparationState(state);
                friend.ChooseVersion=diff=>{throw new IOException("Unexpected version prompt");};
                friend.ChooseUpdates=count=>{throw new IOException("Unexpected update prompt");};
                foreach(string scenario in new[]{"delta","full","settings-only"}){
                    bool full=scenario=="full",settingsOnly=scenario=="settings-only";
                    if(!settingsOnly)WriteSyncFile(to,pinned,full?"receiver newer":"receiver older");
                    if(full||settingsOnly){
                        WriteSyncFile(to,settings,"return { sensitivity = 8 }");
                        WriteSyncFile(to,json,"{\"speed\":8}");
                    }
                    var sent=host.BeginDeferred(state,new[]{"Extra"},true,compareBeforePack:true);
                    sent.GeneratedConfigSelection=new[]{settings,json}.Select(path=>new P2POutputSelection{
                        Owner="Extra",Path=path,Hash=InstalledSnapshot.GeneratedConfigHash(path,InstalledSnapshot.ReadGeneratedConfig(from,path))
                    }).ToArray();
                    var received=friend.Accept(host.Invitation(sent),to,true);
                    ConnectTo(friend,host);
                    Wait(()=>{if(sent.Error!=null)throw new IOException(sent.Error);return friend.HasSyncPreview(received);},"Missing official preview.");
                    if(scenario=="delta"){
                        var shellReview=friend.CompareIncoming(received);
                        shellReview.ReceiveOptions=new P2PReceiveOptions{Exact=true,BackupUpdates=true};
                        Directory.CreateDirectory(Safe.In(to,receiverShell));
                        string folderError="";
                        try{friend.SubmitSyncChoice(shellReview,false);}catch(IOException ex){folderError=ex.Message;}
                        Check(checks,folderError.Contains(receiverShell)&&folderError.Contains("1")&&!friend.HasSyncChoice(received)&&
                            Directory.Exists(Safe.In(to,receiverShell))&&Directory.Exists(Safe.In(from,hostShell+"/nested/empty")),
                            "Host-only empty REDmod and receiver-only empty tweak groups block preflight, preserving both directories.");
                        Directory.CreateDirectory(Safe.In(to,hostShell));
                        Directory.Delete(Safe.In(to,receiverShell));
                        Check(checks,!File.Exists(Safe.In(to,settings))&&shellReview.GeneratedConfigs.Contains(settings)&&
                            shellReview.GeneratedConfigs.Contains(json),"The initial comparison includes both selected host settings while the receiver still lacks them.");
                        WriteSyncFile(to,extraAsi,"extra plugin");
                        bool asiBlocked=false;
                        try{friend.SubmitSyncChoice(shellReview,false);}catch(IOException){asiBlocked=true;}
                        Check(checks,asiBlocked&&!friend.HasSyncChoice(received)&&File.Exists(Safe.In(to,extraAsi)),
                            "A top-level ASI plug-in blocks exact transfer without authorizing removal.");
                        File.Delete(Safe.In(to,extraAsi));
                        WriteSyncFile(to,unknown,"unknown local mod");
                        var first=friend.CompareIncoming(received,full:full);
                        first.ReceiveOptions=new P2PReceiveOptions{Exact=true,BackupUpdates=true};
                        bool refused=false;
                        try{friend.SubmitSyncChoice(first,full);}catch(IOException){refused=true;}
                        Check(checks,refused&&!friend.HasSyncChoice(received)&&File.Exists(Safe.In(to,unknown)),
                            "An unregistered active mod prevents exact sync before ZIP preparation and stays on disk.");
                        File.Delete(Safe.In(to,unknown));
                    }
                    int decisions=0;
                    friend.ChooseIncoming(received,full,review=>{
                        decisions++;
                        Check(checks,review.Exact&&review.Different.Contains("Mod de teste")&&
                            !review.Extras.Any(extra=>extra.Files.Any(file=>file.Path==hostShell)),
                            "Initial review identifies divergent installed bytes and omits matching empty groups.");
                        if(settingsOnly)Check(checks,review.Required.Length==0,"When only settings differ, the differential transfer requests no mod payload.");
                        review.ReceiveOptions=new P2PReceiveOptions{Exact=true,BackupUpdates=true};
                        return new int[0];
                    }).GetAwaiter().GetResult();
                    Wait(()=>{
                        if(sent.Error!=null||received.Error!=null)throw new IOException("Exact sync: "+sent.Error+" "+received.Error);
                        return received.Completed&&sent.Completed;
                    },"The official package did not complete on both peers.");
                    var installed=friend.InstalledManifest(received);
                    Check(checks,installed.Files.Count(file=>file.Generated)==2&&new[]{settings,json}.All(path=>
                        Safe.Hash(Safe.In(to,path))==Safe.Hash(Safe.In(from,path)))&&received.ReceivedGeneratedConfigs.Contains(settings),
                        full?"Full sync replaces divergent host settings without a second prompt.":settingsOnly?
                            "Settings-only sync restores both host configurations.":"Delta sync installs missing Lua and JSON settings without manual copying.");
                    if(settingsOnly)Check(checks,installed.Files.Where(file=>file.Kind=="file").All(file=>file.ReuseLocal),
                        "All unchanged files are reused on a settings-only transfer.");
                    Check(checks,decisions==1&&installed.ManualUpdateMods.Contains("Extra")&&
                        installed.Files.Where(file=>file.Kind=="file").All(file=>Safe.Hash(Safe.In(to,file.Path))==Safe.Hash(Safe.In(from,file.Path))),
                        full?"Full receive retains the ignored release and matches every host file.":"Differential receive retains the ignored release and matches every host file.");
                }
                WriteSyncFile(to,settings,"return { sensitivity = 7 }");
                var without=host.BeginDeferred(state,new[]{"Extra"},true,compareBeforePack:true);
                without.GeneratedConfigSelection=new P2POutputSelection[0];
                var localSettings=friend.Accept(host.Invitation(without),to,true);
                ConnectTo(friend,host);
                Wait(()=>{if(without.Error!=null)throw new IOException(without.Error);return friend.HasSyncPreview(localSettings);},"Missing preview without host settings.");
                var excluded=friend.CompareIncoming(localSettings);
                excluded.ReceiveOptions=new P2PReceiveOptions{Exact=true};
                string reason="";
                try{friend.SubmitSyncChoice(excluded,false);}catch(IOException ex){reason=ex.Message;}
                Check(checks,excluded.GeneratedConfigs.Length==0&&reason.Contains("Lua")&&!friend.HasSyncChoice(localSettings)&&
                    File.ReadAllText(Safe.In(to,settings))=="return { sensitivity = 7 }",
                    "Opting out keeps local settings and a divergent Lua prevents a false exact completion.");
                WriteSyncFile(to,unknown,"receiver-only mod");
                File.Delete(Safe.In(to,pinned));
                foreach(bool full in new[]{true,false}){
                    var simple=host.BeginDeferred(state,new[]{"Extra"},true,compareBeforePack:true,modsOnly:true);
                    var target=friend.Accept(host.Invitation(simple),to,true);
                    ConnectTo(friend,host);
                    Wait(()=>{if(simple.Error!=null)throw new IOException(simple.Error);return friend.HasSyncPreview(target);},"Missing mods-only preview.");
                    friend.ChooseIncoming(target,full,review=>{
                        Check(checks,review.ModsOnly&&!review.Exact&&review.Extras.Any(extra=>extra.Files.Any(file=>file.Path==unknown))&&review.GeneratedConfigs.Length==0,
                            "A simple invitation flags local extras and does not request host settings.");
                        review.ReceiveOptions=new P2PReceiveOptions{UpdateKnown=true,BackupUpdates=true};
                        return new int[0];
                    }).GetAwaiter().GetResult();
                    Wait(()=>{
                        if(simple.Error!=null||target.Error!=null)throw new IOException("Simple sync: "+simple.Error+" "+target.Error);
                        return simple.Completed&&target.Completed;
                    },"Simple sync did not finish.");
                    Check(checks,friend.InstalledManifest(target).ModsOnly&&Safe.Hash(Safe.In(to,pinned))==Safe.Hash(Safe.In(from,pinned))&&File.ReadAllText(Safe.In(to,unknown))=="receiver-only mod"&&
                        File.ReadAllText(Safe.In(to,settings))=="return { sensitivity = 7 }",
                        "Simple sync preserves the local config and extra mod in "+(full?"full":"differential")+" mode.");
                }
            }
            Safe.WriteJson(result,new{Passed=true,Tests=checks});
        }catch(Exception error){
            Safe.WriteJson(result,new{Passed=false,Tests=checks,Error=error.ToString()});throw;
        }
    }

    static void WriteSyncFile(string root,string path,string content){
        string target=Safe.In(root,path);
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        File.WriteAllText(target,content);
    }

    static void Rollback(string root,List<string> checks){
        var source=Source(root,"rollback","rollback.txt","incoming");
        string target=Target(root,"rollback-target"),data=Path.Combine(root,"rollback-data"),zip=Path.Combine(root,"rollback-snapshot.zip");
        File.WriteAllText(Safe.In(target,"mods/rollback.txt"),"local before");
        InstalledSnapshot.Create(zip,source.Item1,new[]{source.Item1.List.Mods.Single().Id},Catalog,source.Item2,true,_=>{});
        var installer=new InstalledSnapshotInstaller(target,data,Catalog,true);
        string transaction=null;
        try{
            installer.Install(zip,Safe.Hash(zip),message=>{
                if(message.StartsWith("Instalado:",StringComparison.Ordinal))throw new OperationCanceledException();
            },-1,_=>true,id=>transaction=id);
            throw new IOException("Installation should have been interrupted after a write.");
        }catch(OperationCanceledException){}
        Check(checks,transaction!=null&&File.ReadAllText(Safe.In(target,"mods/rollback.txt"))=="incoming",
            "An interrupted write leaves a durable transaction for recovery.");
        installer.DiscardInterrupted(transaction,zip,Safe.Hash(zip));
        Check(checks,File.ReadAllText(Safe.In(target,"mods/rollback.txt"))=="local before",
            "Discard restores the recorded prior version of the interrupted file.");
        installer.Install(zip,Safe.Hash(zip),_=>{},-1,_=>true);
        Check(checks,File.ReadAllText(Safe.In(target,"mods/rollback.txt"))=="incoming",
            "The rollback clears the unfinished transaction so a subsequent installation can proceed.");
    }

    static Tuple<GeneralModState,string> Source(string root,string name,string filename,string content,string game=null,string data=null){
        game=game??Target(root,name);
        data=data??Path.Combine(root,name+"-data");
        string archive=Path.Combine(root,name+".zip");
        using(var zip=ZipFile.Open(archive,ZipArchiveMode.Create))
        using(var output=new StreamWriter(zip.CreateEntry("mods/"+filename).Open()))output.Write(content);
        var state=new GeneralModState{Destination=game};
        string id="fixture-"+name;
        state.List.Mods.Add(new GeneralModEntry{Id=id,Name=name,DefaultVariant="default",Variants=new List<GeneralModVariant>{
            new GeneralModVariant{Id="default",Name="Main",Sources=new List<string>{archive}}}});
        new GeneralModInstaller(game,Path.Combine(data,"Instalacoes")).Install(archive,id+"/default/0/"+archive,_=>{});
        return Tuple.Create(state,data);
    }

    static string Target(string root,string name){
        string path=Safe.In(root,name);
        Directory.CreateDirectory(Safe.In(path,"mods"));
        File.WriteAllText(Safe.In(path,".fixture-only"),"test");
        return path;
    }

    static P2PService Service(string root,string name,string data,string helper,bool start=true,FixedCatalog catalog=null){
        var service=new P2PService(Path.Combine(root,name),Path.Combine(root,name+"-files"),true,true);
        service.EnableInstalledReceive(catalog??Catalog,data,true);
        if(start)service.Start(_=>{},helper);
        return service;
    }

    static void ConnectTo(P2PService receiver,P2PService sender){
        receiver.Engine.ConfigurePeer(sender.Engine.Device,"tcp://127.0.0.1:"+sender.Engine.ListenPort);
    }

    static void Wait(Func<bool> condition,string error){
        var elapsed=Stopwatch.StartNew();
        while(!condition()){
            if(elapsed.ElapsedMilliseconds>45000)throw new IOException(error);
            Thread.Sleep(75);
        }
    }

    static void Check(List<string> checks,bool value,string description){
        if(!value)throw new IOException(description);
        checks.Add(description);
    }
}
