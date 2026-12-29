using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

// Synthetic traffic only. The two helpers speak their normal protocol through
// a loopback-only TCP link. It never reads or changes the application messages.
internal static class GeneralP2PWanTests {
    sealed class Link : IDisposable {
        readonly TcpListener listener=new TcpListener(IPAddress.Loopback,0);
        readonly HashSet<TcpClient> clients=new HashSet<TcpClient>();
        readonly int port;
        readonly Task accepting;
        volatile bool offline,closed;
        long bytes;
        internal int Connections;
        internal long Bytes {get{return Interlocked.Read(ref bytes);}}
        internal string Address {get{return "tcp://127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;}}
        internal Link(int port){
            this.port=port;
            listener.Start();
            accepting=Accept();
        }

        async Task Accept(){
            var workers=new List<Task>();
            while(!closed){
                TcpClient client;
                try{client=await listener.AcceptTcpClientAsync().ConfigureAwait(false);}
                catch(InvalidOperationException){if(closed)break;throw;}
                catch(SocketException){if(closed)break;throw;}
                lock(clients){
                    if(offline||closed){client.Close();continue;}
                    clients.Add(client);
                }
                workers.Add(Forward(client));
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        async Task Forward(TcpClient client){
            using(client)
            using(var host=new TcpClient()){
                try{
                    await host.ConnectAsync(IPAddress.Loopback,port).ConfigureAwait(false);
                    Interlocked.Increment(ref Connections);
                    if(closed||offline)return;
                    var inbound=client.GetStream();
                    var outbound=host.GetStream();
                    var up=Copy(inbound,outbound,false);
                    var down=Copy(outbound,inbound,true);
                    await Task.WhenAny(up,down).ConfigureAwait(false);
                    client.Close();host.Close();
                    await Task.WhenAll(up,down).ConfigureAwait(false);
                }catch(IOException){}catch(SocketException){}catch(ObjectDisposedException){}
                catch(InvalidOperationException){if(!closed&&!offline)throw;}
                finally{lock(clients)clients.Remove(client);}
            }
        }
        async Task Copy(NetworkStream source,NetworkStream dest,bool down){
            var buffer=new byte[16384];
            int turn=0;
            try{
                while(!closed&&!offline){
                    int count=await source.ReadAsync(buffer,0,buffer.Length).ConfigureAwait(false);
                    if(count==0)break;
                    // 40–80 ms of variable delay per chunk. Smaller reads may reduce throughput.
                    await Task.Delay(40+((turn++%5)*10)).ConfigureAwait(false);
                    await dest.WriteAsync(buffer,0,count).ConfigureAwait(false);
                    if(down)Interlocked.Add(ref bytes,count);
                }
            }catch(IOException){}catch(ObjectDisposedException){}
        }
        internal void Disconnect(){
            lock(clients){
                offline=true;
                foreach(var client in clients.ToArray())client.Close();
            }
        }
        internal void Restore(){offline=false;}
        public void Dispose(){closed=true;listener.Stop();Disconnect();accepting.GetAwaiter().GetResult();}
    }

    internal static FixedCatalog Catalog(string root,out HashSet<string> absent,byte[] payload){
        FixedAsset asset;
        var catalog=OnlineTests.MakeCatalog(root,out asset);
        absent=new HashSet<string>();
        for(int i=0;i<177;i++){
            string id="fixture-"+i;
            var files=new List<FixedFile>();
            // Three entirely absent mods with 1, 3 and 3 files respectively.
            int count=i>=175?3:1;
            for(int j=0;j<count;j++){
                string path="archive/pc/mod/"+id+"-"+j+".archive";
                var content=i==0&&payload!=null?payload:System.Text.Encoding.UTF8.GetBytes("test "+path);
                files.Add(new FixedFile{Asset=asset.Id,Entry=path,Path=path,Size=content.Length,Sha256=InstalledSnapshot.Hash(content)});
            }
            catalog.Packages.Add(new FixedMod{Id=id,Name=id,Profile="Complementos",Version="1",GameVersion="2.5",
                Assets=new List<FixedAsset>{asset},Files=files,Dependencies=new[]{"NightCoop"}});
            if(i>=174)absent.Add(id);
        }
        return catalog;
    }

    static void Wait(Func<bool> done,string stage){
        var watch=Stopwatch.StartNew();
        while(!done()){
            if(watch.Elapsed.TotalSeconds>100)throw new IOException("Timeout: "+stage);
            Thread.Sleep(75);
        }
    }
    static long InterruptReceiver(string root,string helper,GeneralModState state,FixedCatalog catalog,
        FixedFile largeFile,bool cancel,Action<bool,string> check,bool cancelFromHost=false){
        Directory.CreateDirectory(root);
        string target=OnlineTests.Fixture(root,"b"),data=Safe.In(root,"rd");
        string file=Safe.In(target,largeFile.Path);
        var preset=GeneralPresetProfiles.Selected(state);
        Func<P2PService> open=()=>{
            var peer=new P2PService(Safe.In(root,"r"),Safe.In(root,"in"),true,true);
            peer.EnableInstalledReceive(catalog,data,true);
            return peer;
        };
        using(var host=new P2PService(Safe.In(root,"h"),Safe.In(root,"out"),true)){
            host.EnableInstalledReceive(catalog,Safe.In(root,"hd"),true);
            host.SetPreparationState(state);
            host.Start(_=>{},helper);
            using(var link=new Link(host.Engine.ListenPort)){
                var sent=host.BeginDeferred(state,preset.ModIds,true,preset.Id,true,true,true);
                string folder;
                using(var receiver=open()){
                    receiver.Start(_=>{},helper);
                    var incoming=receiver.Accept(host.Invitation(sent),target,true,autoSyncOnClean:true);
                    folder=receiver.Folder(incoming);
                    receiver.Engine.ConfigurePeer(host.Engine.Device,link.Address);
                    Wait(()=>{
                        if(sent.Error!=null||incoming.Error!=null)throw new IOException(sent.Error??incoming.Error);
                        return sent.Size>0;
                    },"prepare interruption");
                    long start=link.Bytes;
                    Wait(()=>link.Bytes-start>sent.Size/2,"receive half");
                    check(link.Bytes-start<sent.Size&&!incoming.Completed&&!File.Exists(file)&&
                        Directory.GetFiles(folder).Any(path=>Path.GetFileName(path).Contains("pack.zip")&&new FileInfo(path).Length>0),
                        "The receiver has a partial payload and nothing installed.");
                    if(cancel){
                        receiver.DiscardIncoming(incoming);
                        Wait(()=>sent.Completed&&sent.Recipients.Single().Phase=="discarded"&&
                            !Directory.Exists(host.Folder(sent))&&!Directory.Exists(folder),"cancel and acknowledge");
                    }
                }
                if(cancelFromHost){
                    string prior=Directory.GetFiles(Safe.In(host.Root,"connection-status/"+sent.Id),
                        "host-decision.json",SearchOption.AllDirectories).Single();
                    // Block publication before shutdown. Reopening must retry the
                    // notification independently of the already released ZIP.
                    using(File.OpenRead(prior)){
                        host.CancelSend(sent);
                        Wait(()=>sent.TransportReleased&&!Directory.Exists(host.Folder(sent)),"release canceled host payload offline");
                        host.Dispose();
                    }
                    check(sent.AwaitingCancelReceipt&&Directory.Exists(folder),"An offline receiver keeps its partial until notified.");
                }
                long restart=link.Bytes;
                using(var reopened=open()){
                    var pending=reopened.SnapshotSessions().Single();
                    check(pending.Id==sent.Id,"Restart preserves the transfer identity.");
                    if(cancel){
                        check(pending.Discarded&&!pending.RecoveryPending&&!Directory.Exists(folder)&&!File.Exists(file),
                            "Cancellation leaves no downloaded payload and does not offer recovery.");
                        return 0;
                    }
                    check(pending.RecoveryPending&&!pending.Completed&&Directory.Exists(folder),"A partial ZIP offers recovery.");
                    if(cancelFromHost){
                        using(var restarted=new P2PService(Safe.In(root,"h"),Safe.In(root,"out"),true)){
                            restarted.EnableInstalledReceive(catalog,Safe.In(root,"hd"),true);
                            restarted.Start(_=>{},helper);
                            reopened.Start(_=>{},helper);
                            string control=Safe.In(restarted.Root,"connection-status/"+sent.Id);
                            string status=Directory.GetFiles(control,"host-decision.json",SearchOption.AllDirectories).Single();
                            var outgoing=restarted.SnapshotSessions().Single(s=>s.Id==sent.Id);
                            Wait(()=>restarted.HasCancelNotice(outgoing,reopened.Engine.Device),"republish authenticated cancellation");
                            // Block removal only after publication. Holding the old
                            // progress file here would also forbid its replacement.
                            using(File.OpenRead(status))
                            using(var route=new Link(restarted.Engine.ListenPort)){
                                reopened.Engine.ConfigurePeer(restarted.Engine.Device,route.Address);
                                Wait(()=>pending.Discarded&&pending.ReceiptClosed&&restarted.SnapshotSessions().Any(s=>
                                    s.Id==sent.Id&&s.Recipients.Single().ReceiptClosed),"cancel after both peers restart");
                                check(File.Exists(status)&&!Directory.Exists(folder),"Locked control data does not retain the partial ZIP.");
                            }
                            Wait(()=>!restarted.SnapshotSessions().Any(s=>s.Id==sent.Id),"retry locked control cleanup");
                            check(!File.Exists(file)&&!pending.RecoveryPending&&!Directory.Exists(control),
                                "Remote cancellation releases partial data and status channels without installing.");
                        }
                        return 0;
                    }
                    reopened.PreserveInterrupted(pending);
                    reopened.Start(_=>{},helper);
                    reopened.Engine.ConfigurePeer(host.Engine.Device,link.Address);
                    reopened.RetryInstalled(pending,target);
                    Wait(()=>{
                        if(pending.Error!=null||sent.Error!=null)throw new IOException(pending.Error??sent.Error);
                        return sent.Completed&&pending.Completed;
                    },"finish partial download after restart");
                    long transferred=link.Bytes-restart;
                    check(transferred>0&&transferred<sent.Size&&Safe.Hash(file)==largeFile.Sha256&&sent.PayloadHash==pending.PayloadHash,
                        "Restart reuses verified blocks. Bytes after restart: "+transferred+" / "+sent.Size);
                    Wait(()=>!Directory.Exists(host.Folder(sent))&&!Directory.Exists(folder),"cleanup after restart");
                    return transferred;
                }
            }
        }
    }

    internal static void Run(string parent,string helper){
        string root=OnlineTests.NestedRoot(parent,"wan");
        Safe.NoLinks(root);
        Directory.CreateDirectory(root);
        var checks=new List<string>();
        var clock=Stopwatch.StartNew();
        Action<bool,string> check=(ok,step)=>{
            if(!ok)throw new IOException(step);
            checks.Add(step);
        };
        byte[] bytes=new byte[1536*1024];
        new Random(73).NextBytes(bytes);
        HashSet<string> absent;
        var catalog=Catalog(root,out absent,bytes);
        string source=OnlineTests.Fixture(root,"a"),target=OnlineTests.Fixture(root,"b"),data=Safe.In(root,"rd");
        var state=new GeneralModState{Destination=source,TemplateId=GeneralProjectStore.CyberpunkTemplate,
            List=GeneralModLibrary.Seed(catalog,new ModImportItem[0]),SelectedPreset="all",ProjectName="Coop"};
        var preset=GeneralPresetProfiles.Selected(state);
        var ids=preset.ModIds.ToArray();
        var installed=catalog.Packages.Where(m=>!absent.Contains(m.Id)).ToArray();
        var largeFile=installed.Single(m=>m.Id=="fixture-0").Files.Single();
        foreach(var file in installed.SelectMany(mod=>mod.Files)){
            string local=Safe.In(source,file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(local));
            File.WriteAllBytes(local,file==largeFile?bytes:System.Text.Encoding.UTF8.GetBytes("test "+file.Path));
        }
        long resumedBytes;
        try{
            resumedBytes=InterruptReceiver(Safe.In(root,"retry"),helper,state,catalog,largeFile,false,check);
            InterruptReceiver(Safe.In(root,"cancel"),helper,state,catalog,largeFile,true,check);
            InterruptReceiver(Safe.In(root,"remote"),helper,state,catalog,largeFile,false,check,true);
        }catch(Exception ex){
            Safe.WriteJson(Safe.In(root,"resultado-recovery.json"),new{Passed=false,Tests=checks,Error=ex.ToString()});throw;
        }
        var store=new GeneralProjectStore(Safe.In(root,"saved"));
        using(var host=new P2PService(Safe.In(root,"h"),Safe.In(root,"out"),true))
        using(var receiver=new P2PService(Safe.In(root,"r"),Safe.In(root,"in"),true)){
            host.EnableInstalledReceive(catalog,Safe.In(root,"hd"),true);
            receiver.EnableInstalledReceive(catalog,data,true);
            host.SetPreparationState(state);
            receiver.RegisterProject=s=>{store.CreateReceived(s,data,catalog);return true;};
            var approve=new TaskCompletionSource<bool>();
            int prompts=0;
            host.ConfirmConnection=s=>{Interlocked.Increment(ref prompts);return approve.Task;};
            host.Start(_=>{},helper);receiver.Start(_=>{},helper);
            using(var link=new Link(host.Engine.ListenPort)){
                var sent=host.BeginDeferred(state,ids,true,preset.Id,true,true,true);
                var incoming=receiver.Accept(host.Invitation(sent),target,true,autoSyncOnClean:true);
                host.ArmConnectionDiagnostic(sent.Id,true);
                receiver.ArmConnectionDiagnostic(incoming.Id,false);
                Action<string> step=label=>Safe.WriteJson(Safe.In(root,"status.json"),new{Stage=label,Ms=clock.ElapsedMilliseconds,
                    Connections=link.Connections,Bytes=link.Bytes,HostError=sent.Error,ReceiverError=incoming.Error});
                long bytesAtCut=0,zipSize=0;
                try{
                    receiver.Engine.ConfigurePeer(host.Engine.Device,link.Address);
                    step("pairing");
                    Wait(()=>receiver.TransferStatus(incoming).HostDecision==P2PService.HostWaiting,"host prompt");
                    check(prompts==1&&sent.Recipients.Length==0&&sent.PayloadHash==null&&link.Bytes>0,
                        "A single verified request reaches the host through the slow link before any transfer.");
                    Wait(()=>incoming.ConnectionObserved,"first connection");
                    link.Disconnect();
                    step("offline before approval");
                    Wait(()=>!incoming.ConnectionObserved&&incoming.DisconnectedUtc!=null,"disconnect during pairing");
                    Wait(()=>receiver.GetConnectionDiagnostic(incoming.Id).Phase=="connection_lost","diagnose lost connection");
                    string firstDisconnect=incoming.DisconnectedUtc;
                    approve.SetResult(true);
                    Wait(()=>sent.Recipients.Length==1,"approval while offline");
                    check(prompts==1&&sent.Size==0&&!incoming.Completed,"Approval during an outage retains the request without starting a download.");
                    step("approved offline");
                    link.Restore();
                    Wait(()=>incoming.ConnectionObserved,"reconnect during pairing");
                    step("reconnected");
                    Wait(()=>{
                        if(sent.Error!=null||incoming.Error!=null)throw new IOException(sent.Error??incoming.Error);
                        return sent.Size>0;
                    },"host package ready");
                    // ready.json can arrive after pack.zip. Count bytes at the bridge from
                    // the moment the host prepares the ZIP, independently of the receiver UI.
                    long beforeTransfer=link.Bytes;
                    Wait(()=>link.Bytes-beforeTransfer>bytes.Length/3,"partial download");
                    link.Disconnect();
                    bytesAtCut=link.Bytes;
                    zipSize=sent.Size;
                    step("offline");
                    check(!incoming.Completed&&incoming.ReceiptId==null&&link.Bytes<sent.Size&&sent.Size>bytes.Length,
                        "Data was in flight and even the cumulative traffic was smaller than the ZIP.");
                    Wait(()=>!incoming.ConnectionObserved&&incoming.DisconnectedUtc!=firstDisconnect,"disconnect");
                    Wait(()=>host.GetConnectionDiagnostic(sent.Id).Phase=="connection_lost"&&
                        receiver.GetConnectionDiagnostic(incoming.Id).Phase=="connection_lost","both peers observed interruption");
                    Thread.Sleep(3500);
                    check(!incoming.Completed&&!sent.Completed&&incoming.ReceiptId==null&&!File.Exists(Safe.In(target,installed[0].Files[0].Path)),
                        "Disconnecting mid-download does not confirm or install a partial file.");
                    step("reconnecting");
                    link.Restore();
                    Wait(()=>{
                        var error=sent.Error??incoming.Error??incoming.ProjectError;
                        if(error!=null)throw new IOException(error);
                        return incoming.ListImported&&sent.Completed;
                    },"receipt after reconnection");
                    check(prompts==1&&link.Connections>=2&&receiver.SnapshotSessions().Single()==incoming&&sent.Recipients.Single().Phase=="installed",
                        "The same invitation recovers without duplicate consent or duplicate sessions.");
                    var manifest=receiver.InstalledManifest(incoming);
                    check(incoming.PayloadHash==sent.PayloadHash&&ids.Length==179&&manifest.List.Mods.Count==176&&incoming.ModsOutsidePack==3&&
                        new HashSet<string>(manifest.List.Mods.Select(m=>m.Id)).SetEquals(installed.Select(m=>m.Id))&&
                        installed.SelectMany(m=>m.Files).All(f=>Safe.Hash(Safe.In(target,f.Path))==f.Sha256),
                        "After reconnection the 176 delivered mods and ZIP match the host.");
                    var project=store.Load(store.Read().Projects.Single(),true);
                    check(project.List.Presets.Single(p=>p.Id==preset.Id).ModIds.SequenceEqual(ids)&&
                        catalog.Packages.Where(m=>absent.Contains(m.Id)).SelectMany(m=>m.Files).All(f=>!File.Exists(Safe.In(target,f.Path))),
                        "All 179 catalog entries survive while the seven absent files stay absent.");
                    Wait(()=>!Directory.Exists(host.Folder(sent))&&!Directory.Exists(receiver.Folder(incoming)),"cleanup");
                    check(receiver.GetConnectionDiagnostic(incoming.Id).Phase=="connected"&&
                        host.GetConnectionDiagnostic(sent.Id).Phase==P2PService.HostApproved,
                        "Both sides recover from a lost connection in their local diagnostics.");
                    step("complete");
                }catch(Exception ex){step(ex.Message);throw;}
                Safe.WriteJson(Safe.In(root,"resultado-wan.json"),new{Passed=true,Tests=checks,LoopbackOnly=true,
                    TrafficAtSecondCut=bytesAtCut,ZipBytes=zipSize,BytesAfterRestart=resumedBytes,Approvals=prompts,Installed=installed.Length,CatalogItems=ids.Length,
                    Milliseconds=clock.ElapsedMilliseconds,DownstreamBytes=link.Bytes,Connections=link.Connections});
            }
        }
    }
}
