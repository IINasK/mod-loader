using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class GeneralP2PAutomaticTests {
    internal static int Run(string parent,string helper){
        string root=OnlineTests.NestedRoot(parent,"automatic-");Directory.CreateDirectory(root);var checks=new List<string>();
        Action<bool,string> check=(ok,text)=>{if(!ok)throw new IOException(text);checks.Add(text);};
        string key=new string('a',64),folder="ml-"+new string('b',32),device=String.Join("-",Enumerable.Repeat("AAAAAAA",8));string proof=P2PService.AcceptanceProof(key,folder,device);
        check(P2PService.AcceptanceMatches(proof,key,folder,device),"Invitation capability authenticates the accepting TLS device.");
        check(!P2PService.AcceptanceMatches(proof,new string('c',64),folder,device),"A pending device without the invitation secret cannot join.");
        check(!P2PService.AcceptanceMatches(proof,key,"ml-"+new string('c',32),device),"Acceptance cannot be replayed into a different session.");
        check(!P2PService.AcceptanceMatches(proof,key,folder,String.Join("-",Enumerable.Repeat("BBBBBBB",8))),"Acceptance proof is bound to its exact TLS device.");
        GeneralStyle.UseTheme("black");GeneralStyle.AnimationsEnabled=false;
        foreach(var color in new[]{GeneralStyle.Background,GeneralStyle.Surface,GeneralStyle.Foreground,GeneralStyle.Muted,GeneralStyle.Accent,GeneralStyle.Primary,GeneralStyle.Line,GeneralStyle.SoftLine,GeneralStyle.Selection})check(color.R==color.G&&color.G==color.B,"Black theme structural color is neutral grayscale: "+color.ToArgb());
        var catalog=new FixedCatalog{Schema=1,Id="automatic-fixture",GameVersion="2.5",GameFileVersion="2.5.0.0",Packages=new List<FixedMod>(),Defaults=new List<FixedDefault>()};
        string game=Path.Combine(root,"game"),target=Path.Combine(root,"target"),data=Path.Combine(root,"data"),receivedData=Path.Combine(root,"received"),archive=Path.Combine(root,"original.zip");Directory.CreateDirectory(game);Directory.CreateDirectory(target);File.WriteAllText(Path.Combine(target,".fixture-only"),"test");
        using(var zip=ZipFile.Open(archive,ZipArchiveMode.Create))using(var output=new StreamWriter(zip.CreateEntry("mods/test.txt").Open()))output.Write("automatic acceptance");
        var state=new GeneralModState{Destination=game,Theme="black"};state.List.Mods.Add(new GeneralModEntry{Id="fixture",Name="Fixture",DefaultVariant="default",Variants=new List<GeneralModVariant>{new GeneralModVariant{Id="default",Name="Main",Sources=new List<string>{archive}}}});
        state.ManualUpdateMods.Add("fixture");
        state.List.Mods[0].Description="Descrição do anfitrião";
        const string alternate="https://www.nexusmods.com/cyberpunk2077/mods/33230?tab=files&file_id=162991";
        state.List.Mods[0].Variants.Add(new GeneralModVariant{Id="alternate",Name="Alternate",Sources=new List<string>{alternate}});
        const string otherSource="https://github.com/example/coop-fixture/releases/download/v1.0/extra.zip";
        state.List.Mods.Add(new GeneralModEntry{Id="other",Name="Other preset mod",DefaultVariant="default",
            Variants=new List<GeneralModVariant>{new GeneralModVariant{Id="default",Name="Main",Sources=new List<string>{otherSource}}}});
        state.List.Presets.Add(new GeneralModPreset{Id="other-preset",Name="Outro DLC",ModIds=new List<string>{"other"}});
        state.List.Presets.Add(new GeneralModPreset{Id="shared-preset",Name="Com DLC",ModIds=new List<string>{"fixture"}});
        state.ManualUpdateMods.Add("other");
        state.SelectedPreset="shared-preset";state.ProjectName="Projeto de teste";
        string otherArchive=Path.Combine(root,"extra.zip");
        using(var zip=ZipFile.Open(otherArchive,ZipArchiveMode.Create))
        using(var output=new StreamWriter(zip.CreateEntry("mods/other.txt").Open()))output.Write("other preset content");
        new GeneralModInstaller(game,Path.Combine(data,"Instalacoes")).Install(otherArchive,"other/default/0/"+otherSource,_=>{});
        new GeneralModInstaller(game,Path.Combine(data,"Instalacoes")).Install(archive,"fixture/default/0/"+archive,_=>{});File.Delete(archive);
        var library=new GeneralModLibrary(Path.Combine(root,"state.json"));library.Save(state);check(library.Load().Theme=="black","Black theme persists in project state.");var projects=new GeneralProjectStore(Path.Combine(root,"projects"));projects.SavePreferences("black","pt",null);check(projects.Read().Theme=="black","Black theme persists in the home preferences.");
        string interruptedId;
        using(var sender=new P2PService(Path.Combine(root,"sender"),Path.Combine(root,"send-files"),true))using(var receiver=new P2PService(Path.Combine(root,"receiver"),Path.Combine(root,"receive-files"),true)){
            sender.EnableInstalledReceive(catalog,data,true);receiver.EnableInstalledReceive(catalog,receivedData,true);sender.Start(_=>{},helper);receiver.Start(_=>{},helper);
            var previewSession=new P2PSession{Sender=true,Lifecycle=true,Recipients=new[]{new P2PRecipient()}};
            int polls=0;
            bool canceled=false;
            try{
                SnapshotVerification.Hash(Safe.In(game,"mods/test.txt"),()=>{
                    if(++polls==2)previewSession.Recipients[0].Phase="discarded";
                    sender.CheckPreviewActive(previewSession);
                });
            }catch(OperationCanceledException){canceled=true;}
            check(canceled&&polls==2&&!previewSession.Completed&&!previewSession.Discarded,
                "A remote discard cancels an active preview hash before the host closes the transfer.");
            int hostChoices=0,receivedSounds=0,hostFinished=0;
            sender.Notice=complete=>{if(complete)System.Threading.Interlocked.Increment(ref hostFinished);else System.Threading.Interlocked.Increment(ref hostChoices);};
            receiver.Notice=complete=>{if(complete)System.Threading.Interlocked.Increment(ref receivedSounds);};
            var libraryReceived=new GeneralProjectStore(Path.Combine(root,"p"));
            receiver.RegisterProject=session=>{libraryReceived.CreateReceived(session,receivedData,catalog);return true;};
            int nexusQueries=0;
            receiver.ReviewReceived=list=>GeneralNexusInfo.ReviewReceivedList(list,url=>{
                System.Threading.Interlocked.Increment(ref nexusQueries);
                return Task.FromResult(new GeneralSourceInfo{Name="Mod from Nexus",ModVersion="1.5",NexusChecked=true,Tags=new[]{"From Nexus"}});
            });
            Exception failure=null;P2PSession sent=null,accepted=null;
            using(var host=new Form{ShowInTaskbar=false,StartPosition=FormStartPosition.Manual,Location=new Point(-30000,-30000)})using(var dialog=new GeneralP2PDialog(sender,state,catalog)){
                dialog.ShowInTaskbar=false;dialog.StartPosition=FormStartPosition.Manual;dialog.Location=new Point(-30000,-30000);
                sender.ConfirmConnection=session=>GeneralP2PDialog.AskConnection(host,()=>dialog.Visible?(Control)dialog:host,sender,session);
                host.Shown+=async(s,e)=>{try{
                    dialog.Show(host);var output=(TextBox)dialog.Content.Controls.Find("p2p-output",true).Single();var copy=(Button)dialog.Content.Controls.Find("p2p-copy",true).Single();
                    await Wait(()=>copy.Enabled,"No automatic invitation appeared.");sent=sender.Sessions.Single();
                    const string configPath="mods/example/settings.lua";
                    string configLocal=Safe.In(game,configPath);
                    Directory.CreateDirectory(Path.GetDirectoryName(configLocal));File.WriteAllText(configLocal,"return { scale = 3 }");
                    var inventory=new ModOutputIndex(data,game);
                    inventory.Reconcile(new[]{new P2PSyncDifference{ModId="fixture",Path=configPath,Kind="associated",LocalInModFolder=true}});
                    check(sent.ModsOnly&&(sent.GeneratedConfigSelection==null||sent.GeneratedConfigSelection.Length==0)&&
                        dialog.Content.Controls.Find("p2p-send-configs",true).Length==0,
                        "New invitations transfer the installed mods without the generated settings.");
                    string offer=output.Text;copy.PerformClick();
                    await Wait(()=>Clipboard.GetText()==offer,"Copying the invitation did not finish.");
                    check(sent.Automatic,"Opening fills a copy-only automatic invitation.");
                    var sendLabel=dialog.Content.Controls.Find("p2p-send-label",true).Single();
                    check(sendLabel.Text.EndsWith(P2PService.DiagnosticId(sent.Id),StringComparison.Ordinal),"The host sees the ID of the current invitation.");
                    await Task.Delay(1300);check(sent.PayloadHash==null&&!Directory.GetFiles(sender.Folder(sent),"*.zip*").Any(),"Leaving the dialog open without a friend creates no ZIP or partial ZIP.");
                    check(dialog.Content.Controls.Find("p2p-card",true).Length==0,"An unaccepted invitation does not create a transfer card.");Capture(dialog,Path.Combine(root,"waiting-black.png"));
                    sender.ObserveConnectionDiagnostics(DateTime.UtcNow.AddSeconds(31));
                    var hostReport=sender.GetConnectionDiagnostic(sent.Id);
                    check(hostReport!=null&&hostReport.Phase=="no_verified_request"&&hostReport.LocalApiResponded==true,
                        "An unanswered invitation records a local host diagnostic.");
                    using(var diagnostics=new GeneralP2PDiagnosticDialog(sender)){
                        diagnostics.Show(host);
                        var copyReport=(Button)diagnostics.Content.Controls.Find("p2p-diagnostic-copy",true).Single();
                        var sendDiagnostics=(Button)diagnostics.Content.Controls.Find("p2p-diagnostic-send",true).Single();
                        check(new[]{copyReport,sendDiagnostics}.All(button=>button.Parent.ClientRectangle.Contains(button.Bounds)),
                            "Diagnostic actions fit their footer.");
                        check(!sendDiagnostics.Enabled&&diagnostics.Content.Controls.Find("p2p-diagnostic-endpoint",true).Length==0,
                            "A host with no received invitation cannot send a report and there is no web endpoint.");
                        copyReport.PerformClick();
                        check(Clipboard.GetText()==Safe.Json.Serialize(hostReport),"Copy diagnostics copies the sanitized report.");
                        diagnostics.Close();
                    }
                    dialog.Hide();
                    receiver.ArmConnectionDiagnostic(sent.Id,false);
                    using(var together=new System.Threading.Barrier(2)){
                        var requests=Enumerable.Range(0,2).Select(index=>Task.Run(()=>{
                            if(!together.SignalAndWait(10000))throw new IOException("Simultaneous invitation test could not start.");
                            return receiver.Accept(offer,target,true);
                        })).ToArray();
                        var answers=await Task.WhenAll(requests);
                        accepted=answers[0];
                        check(Object.ReferenceEquals(accepted,answers[1])&&receiver.SnapshotSessions().Length==1&&
                            Safe.Json.Deserialize<List<P2PSession>>(File.ReadAllText(Path.Combine(receiver.Root,"sessions.json"))).Count==1,
                            "Simultaneous attempts with the same invitation persist just one usable session.");
                    }
                    receiver.ObserveConnectionDiagnostics(DateTime.UtcNow.AddSeconds(31));
                    var receiveReport=receiver.GetConnectionDiagnostic(accepted.Id);
                    string copied=Safe.Json.Serialize(receiveReport);
                    check(receiveReport.Id==hostReport.Id&&receiveReport.Side=="receiver"&&hostReport.Side=="host"&&
                        receiveReport.Phase=="peer_unreachable"&&receiveReport.PeerConnected==false,
                        "Both sides share an ID and a disconnected receiver records the failed stage.");
                    check(!new[]{offer,sent.Id,sent.Hash,target,sender.Engine.Device,receiver.Engine.Device}.Any(copied.Contains),
                        "The shareable report excludes the invitation, device IDs and game path.");
                    receiver.Engine.ConfigurePeer(sender.Engine.Device,"tcp://127.0.0.1:"+sender.Engine.ListenPort);
                    await Wait(()=>Application.OpenForms.Cast<Form>().Any(form=>form.Controls.Find("p2p-accept-request",true).Length!=0),"Host did not receive a connection request.");
                    check(sent.Recipients.Length==0&&sent.PayloadHash==null&&hostChoices==1,"A proven invite plays a single sound and waits for the host.");
                    await Wait(()=>receiver.TransferStatus(accepted).HostDecision==P2PService.HostWaiting,
                        "The receiver did not see the pending host decision.");
                    check(!receiver.TransferStatus(accepted).Accepted&&!receiver.HasSyncPreview(accepted)&&sent.Recipients.Length==0,
                        "A verified receiver sees the host decision stage before the host authorizes any package.");
                    check(Object.ReferenceEquals(accepted,receiver.Accept(offer,target,true))&&
                        receiver.ConnectedPeers().Contains(sender.Engine.Device)&&hostChoices==1,
                        "Pasting the same code while awaiting approval keeps the connection and single prompt.");
                    receiver.ObserveConnectionDiagnostics(DateTime.UtcNow.AddSeconds(60));
                    check(receiver.GetConnectionDiagnostic(accepted.Id).Phase==P2PService.HostWaiting,
                        "The decision stage supersedes a previous delay report.");
                    var approve=Application.OpenForms.Cast<Form>().SelectMany(form=>form.Controls.Find("p2p-accept-request",true)).OfType<Button>().Single();
                    check(approve.Parent.Controls.OfType<Button>().All(button=>button.Parent.ClientRectangle.Contains(button.Bounds)),
                        "Approval actions fit their footer.");
                    approve.PerformClick();
                    await Wait(()=>sent.Recipients.Length!=0,"Host did not approve the request without a reply code.");
                    check(sent.Recipients.Single().Device==receiver.Engine.Device,"Host approval pins the proven recipient without a reply code.");
                    await Wait(()=>sender.GetConnectionDiagnostic(sent.Id).Phase=="host_approved","The host diagnostic did not record approval.");
                    await Wait(()=>receiver.TransferStatus(accepted).HostDecision==P2PService.HostApproved,
                        "The receiver did not receive the explicit host approval.");
                    await Wait(()=>receiver.HasSyncPreview(accepted)||sent.Error!=null,"Host did not publish the comparison.");
                    await Wait(()=>receiver.GetConnectionDiagnostic(accepted.Id).Phase=="connected","The receiver diagnostic did not record recovery.");
                    check(sent.Error==null&&sent.PayloadHash==null,"The host waits for the receiver's choice before building the pack.");
                    await receiver.ChooseIncoming(accepted,true);
                    await Wait(()=>sent.PayloadHash!=null||sent.Error!=null,"Preparation did not start after the recipient chose a full pack.");check(sent.PayloadHash!=null&&sent.Error==null,"Background service starts preparation even with its dialog hidden.");
                    using(var reopened=new GeneralP2PDialog(sender,state,catalog,false)){
                        reopened.Show(host);
                        await Wait(()=>reopened.Content.Controls.Find("p2p-card",true).Length==1,"The transfer was not reconstructed on reopening.");
                        check(reopened.Content.Controls.Find("p2p-transfers",true).Length==0,"Reopening shows the ongoing transfer as a card without a session selector.");
                        reopened.Close();
                    }
                    dialog.Show();Capture(dialog,Path.Combine(root,"connected-black.png"));
                    await Wait(()=>accepted.Completed||accepted.Error!=null,"Automatic receive did not complete.");check(accepted.Completed&&accepted.Error==null&&File.ReadAllText(Path.Combine(target,"mods/test.txt"))=="automatic acceptance","Receiver installs verified files automatically after one-sided acceptance.");
                    await Wait(()=>sent.Completed&&accepted.ListImported&&!Directory.Exists(sender.Folder(sent))&&!Directory.Exists(receiver.Folder(accepted)),"Automatic transfer temporary cleanup did not finish.");
                    check(!Directory.Exists(Path.Combine(sender.Root,"connection-status",sent.Id))&&
                        !Directory.Exists(Path.Combine(receiver.Root,"connection-status",accepted.Id)),
                        "The per-invite approval folders are cleaned after the transfer.");
                    check(receivedSounds==2&&hostFinished==1,"Download, installation and confirmed send signal completion once per milestone.");
                    var imported=libraryReceived.Load(libraryReceived.Read().Projects.Single());
                    CheckProjectPreview(receiver.InstalledManifest(accepted),check);
                    var mod=imported.List.Mods.Single(item=>item.Id=="fixture");
                    check(imported.SelectedPreset=="shared-preset"&&imported.List.Presets.Count==2&&
                        imported.List.Presets.Single(preset=>preset.Id=="other-preset").ModIds.SequenceEqual(new[]{"other"})&&
                        imported.List.Mods.Single(item=>item.Id=="other").Variants.Single().Sources.SequenceEqual(new[]{otherSource})&&
                        imported.ManualUpdateMods.Contains("other")&&
                        !File.Exists(Safe.In(target,"mods/other.txt"))&&accepted.ModsOutsidePack==0,
                        "The whole project imports with both presets, while only the chosen preset is installed and counted.");
                    check(mod.Name=="Fixture"&&mod.Description=="Descrição do anfitrião"&&imported.ManualUpdateMods.Contains(mod.Id)&&
                        !File.Exists(Safe.In(target,configPath)),"The saved project retains the host's mod name, description and update choice, and excludes generated Lua.");
                    check(mod.Tags.Contains("From Nexus")&&mod.Variants.Single(v=>v.Id=="alternate").SourceInfo[alternate].NexusChecked&&
                        imported.SnapshotReceipts.ContainsKey(mod.Id+"/"+mod.DefaultVariant),
                        "The whole imported list is reviewed, including alternate Nexus sources, and installed mods retain Mod Loader recognition.");
                    var presetMod=GeneralPresetProfiles.Selected(imported).Configurations[mod.Id];
                    check(nexusQueries==1&&presetMod.Tags.Contains("From Nexus")&&
                        presetMod.Variants.Single(v=>v.Id=="alternate").SourceInfo[alternate].NexusChecked,
                        "The saved preset retains alternate Nexus metadata and shares a single lookup with the project.");
                }catch(Exception ex){failure=ex;}if(!dialog.IsDisposed)dialog.Dispose();if(!host.IsDisposed)host.Close();};Application.Run(host);
            }
            if(failure!=null)throw failure;
            sender.SetPreparationState(null);
            var expired=sender.BeginDeferred(state,new[]{"fixture"},true,compareBeforePack:true);
            string expiredCode=sender.OpenInvitation(expired);
            check(expiredCode!=null,"A live invitation can be copied.");
            sender.CancelSend(expired);
            check(expired.Discarded&&sender.OpenInvitation(expired)==null,"The copy action rejects an invitation already cancelled by the host.");
            var current=sender.BeginDeferred(state,new[]{"fixture"},true,compareBeforePack:true);
            string currentCode=sender.OpenInvitation(current);
            var oldReceive=receiver.Accept(expiredCode,target,true);
            receiver.Engine.ConfigurePeer(sender.Engine.Device,"tcp://127.0.0.1:"+sender.Engine.ListenPort);
            Wait(()=>sender.UnmatchedInvitationId==P2PService.DiagnosticId(expired.Id),
                "An expired invitation from a known device was not reported.").GetAwaiter().GetResult();
            var staleTransport=receiver.TransferStatus(oldReceive);
            check(staleTransport.Connected&&!staleTransport.Accepted&&current.Recipients.Length==0&&current.PayloadHash==null,
                "The old invitation reaches the host without being approved or starting a pack.");
            int freshChoices=0;
            sender.ConfirmConnection=session=>{
                if(session==current)System.Threading.Interlocked.Increment(ref freshChoices);
                return Task.FromResult(session==current);
            };
            var freshReceive=receiver.Accept(currentCode,target,true);
            receiver.Engine.ConfigurePeer(sender.Engine.Device,"tcp://127.0.0.1:"+sender.Engine.ListenPort);
            Wait(()=>current.Recipients.Length==1&&sender.UnmatchedInvitationId==null,
                "The fresh invitation did not clear the warning and reach host approval.").GetAwaiter().GetResult();
            check(freshChoices==1&&sender.OpenInvitation(current)==null&&current.PayloadHash==null,
                "The new invitation gets one approval and cannot be copied again after its recipient is assigned.");
            sender.CancelSend(current);
            receiver.PreserveInterrupted(freshReceive);
            receiver.PreserveInterrupted(oldReceive);

            // The same trusted device still needs a fresh invitation proof for the next pack.
            int declined=0;
            sender.ConfirmConnection=session=>{
                System.Threading.Interlocked.Increment(ref declined);
                return Task.FromResult(false);
            };
            var fallback=sender.BeginDeferred(state,new[]{"fixture"},true,exportAllPresets:true,compareBeforePack:true,modsOnly:true);
            sender.ArmConnectionDiagnostic(fallback.Id,true);
            receiver.ArmConnectionDiagnostic(fallback.Id,false);
            string fallbackTarget=Directory.CreateDirectory(Path.Combine(root,"fallback")).FullName;
            File.WriteAllText(Safe.In(fallbackTarget,".fixture-only"),"test");
            var fallbackReceive=receiver.Accept(sender.Invitation(fallback),fallbackTarget,true);
            Wait(()=>declined==1,"A known friend did not request approval for the new invitation.").GetAwaiter().GetResult();
            Wait(()=>receiver.TransferStatus(fallbackReceive).HostDecision==P2PService.HostDeclined,
                "The receiver did not receive the explicit host rejection.").GetAwaiter().GetResult();
            Wait(()=>receiver.GetConnectionDiagnostic(fallback.Id).Phase==P2PService.HostDeclined,
                "The receiver diagnostic did not record the explicit rejection.").GetAwaiter().GetResult();
            check(declined==1&&fallback.Recipients.Length==0&&fallback.PayloadHash==null,"Declining stops transfer and does not repeat the request.");
            var reply=P2PInvite.Decode(receiver.Invitation(fallbackReceive));
            string valid=reply.Encode();
            reply.ManifestHash=new string('d',64);
            bool rejected=false;
            try{sender.Authorize(reply.Encode());}catch(IOException){rejected=true;}
            receiver.ObserveConnectionDiagnostics(DateTime.UtcNow);
            check(rejected&&fallback.Recipients.Length==0&&receiver.GetConnectionDiagnostic(fallback.Id).Phase==P2PService.HostDeclined,
                "A reply without the correct invitation secret cannot supersede the refusal.");
            sender.Authorize(valid);sender.Authorize(valid);
            check(fallback.Recipients.Length==1&&fallback.Recipients[0].Device==receiver.Engine.Device,"Copy reply authorizes only this recipient and is idempotent.");
            check(sender.GetConnectionDiagnostic(fallback.Id).Phase==P2PService.HostApproved,
                "Explicit approval after declining supersedes the earlier refusal in the host diagnostic.");
            Wait(()=>receiver.HasSyncPreview(fallbackReceive)&&receiver.GetConnectionDiagnostic(fallback.Id).Phase=="connected"&&
                receiver.TransferStatus(fallbackReceive).HostDecision==P2PService.HostApproved,
                "The receiver did not recognize the signed approval after declining.").GetAwaiter().GetResult();
            receiver.ChooseIncoming(fallbackReceive,true).GetAwaiter().GetResult();
            Wait(()=>fallback.Completed||fallbackReceive.Error!=null||fallback.Error!=null||fallbackReceive.ProjectError!=null,
                "The manually approved transfer did not finish.").GetAwaiter().GetResult();
            if(fallbackReceive.Error!=null||fallback.Error!=null||fallbackReceive.ProjectError!=null)
                throw new IOException(fallbackReceive.Error??fallback.Error??fallbackReceive.ProjectError);
            var sentStatus=sender.TransferStatus(fallback);
            var receivedStatus=receiver.TransferStatus(fallbackReceive);
            check(fallbackReceive.Completed&&fallbackReceive.ListImported&&fallback.Recipients.Single().Phase=="installed"&&
                sentStatus.Recipients.Single().Finished&&sentStatus.Percent==100&&receivedStatus.Percent==100&&
                receivedStatus.HostDecision!=P2PService.HostDeclined&&sender.GetConnectionDiagnostic(fallback.Id).Phase==P2PService.HostApproved&&
                receiver.GetConnectionDiagnostic(fallback.Id).Phase=="connected"&&
                File.ReadAllText(Safe.In(fallbackTarget,"mods/test.txt"))=="automatic acceptance",
                "After the receipt, both cards and diagnostics reflect the approved, installed and saved project.");
            var second=sender.BeginDeferred(state,new[]{"fixture"});second.Automatic=false;string previous=sender.Invitation(second);var incoming=receiver.Accept(previous,target,true);
            check(sender.UpgradeInvitation(second)&&sender.Invitation(second)!=previous,"Unbound legacy invitations upgrade to automatic acceptance and display an updated code.");
            var upgraded=receiver.Accept(sender.Invitation(second),target,true);check(Object.ReferenceEquals(upgraded,incoming)&&incoming.Automatic,"Receiver upgrades its existing pending session when the updated invitation is pasted, without duplicate files.");
            receiver.Engine.ConfigurePeer(sender.Engine.Device,"tcp://127.0.0.1:"+sender.Engine.ListenPort);
            Wait(()=>second.Peer==receiver.Engine.Device,"Existing device did not authorize its new session via the pending-folder proof.").GetAwaiter().GetResult();check(true,"Already known TLS devices authenticate the next invitation without a new reply code.");
            receiver.Pause(incoming);Wait(()=>sender.TransferStatus(second).RemotePaused,"Sender did not detect the recipient's preparation pause.").GetAwaiter().GetResult();
            var work=Task.Run(()=>sender.PrepareDeferred(second,state,catalog,data,true,_=>{}));
            Wait(()=>second.Stage!=null,"Paused preparation did not begin.").GetAwaiter().GetResult();System.Threading.Thread.Sleep(400);check(!work.IsCompleted&&second.PayloadHash==null&&!second.Paused,"Preparation checkpoints honor the recipient's remote pause before writing payload bytes.");
            sender.Pause(second);receiver.Pause(incoming);System.Threading.Thread.Sleep(1200);check(!work.IsCompleted&&second.Paused&&!incoming.Paused,"Releasing the recipient's pause does not release the sender's own preparation pause.");
            sender.Pause(second);work.GetAwaiter().GetResult();check(second.PayloadHash!=null&&!second.Paused,"Sender can resume its paused preparation and finish the same pack.");
            Wait(()=>incoming.Completed||incoming.Error!=null,"Second automatic receive failed.").GetAwaiter().GetResult();check(incoming.Completed&&incoming.Error==null,"Second automatic session installs after resuming preparation.");
            Wait(()=>second.Completed&&!Directory.Exists(sender.Folder(second))&&!Directory.Exists(receiver.Folder(incoming)),"Second transfer did not clean temporary files.").GetAwaiter().GetResult();
            var interrupted=receiver.Accept(sender.Invitation(sender.BeginDeferred(state,new[]{"fixture"},true,compareBeforePack:true)),target,true);
            interruptedId=interrupted.Id;
            receiver.Pause(interrupted);
            receiver.Engine.Request("PATCH","config/devices/"+interrupted.Peer,new{paused=true});
            check(Convert.ToBoolean(receiver.Engine.Get("config/devices/"+interrupted.Peer)["paused"]),
                "A simulated interruption leaves the helper device paused during invitation refresh.");
        }
        using(var restarted=new P2PService(Path.Combine(root,"receiver"),Path.Combine(root,"receive-files"),true)){
            restarted.Start(_=>{},helper);
            var pending=restarted.SnapshotSessions().Single(session=>session.Id==interruptedId);
            check(!Convert.ToBoolean(restarted.Engine.Get("config/devices/"+pending.Peer)["paused"])&&pending.Paused&&
                Convert.ToBoolean(restarted.Engine.Get("config/folders/"+pending.Id)["paused"]),
                "Restart recovers the temporary device pause without resuming a user-paused transfer.");
        }
        Safe.WriteJson(Path.Combine(root,"resultado-p2p-automatic.json"),new{Passed=true,Tests=checks,LoopbackOnly=true,RealGameTouched=false});return checks.Count;
    }
    static void CheckProjectPreview(InstalledSnapshotManifest preview,Action<bool,string> check){
        string json=Safe.Json.Serialize(preview);
        P2PService.VerifyExactContents(preview,Safe.Json.Deserialize<InstalledSnapshotManifest>(json));
        Action<Action<InstalledSnapshotManifest>,string> reject=(edit,message)=>{
            var changed=Safe.Json.Deserialize<InstalledSnapshotManifest>(json);
            edit(changed);
            bool rejected=false;
            try{P2PService.VerifyExactContents(preview,changed);}catch(IOException){rejected=true;}
            check(rejected,message);
        };
        reject(changed=>changed.Project.Presets.Reverse(),"Changing preset order invalidates the approved preview.");
        reject(changed=>changed.Project.Mods.Single(mod=>mod.Id=="other").Name="Edited",
            "Changes to catalog-only mods invalidate the preview despite identical installed files.");
        reject(changed=>changed.ProjectName="Edited","The approved project name cannot be replaced in transit.");
    }
    static async Task Wait(Func<bool> ready,string failure){var watch=Stopwatch.StartNew();while(!ready()){if(watch.ElapsedMilliseconds>65000)throw new IOException(failure);await Task.Delay(50);}}
    static void Capture(Form form,string file){using(var bitmap=new Bitmap(form.Width,form.Height)){form.DrawToBitmap(bitmap,new Rectangle(Point.Empty,bitmap.Size));bitmap.Save(file);}}
}
