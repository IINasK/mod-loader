using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

internal static class GeneralP2PUiTests {
    static void CheckPartialHistory(P2PService service,FixedCatalog catalog,Action<bool,string> check){
        var item=new P2PSession{Id="ml-"+Guid.NewGuid().ToString("N"),Hash=new string('b',64),Size=12,
            Mode="installed-zip",Name="Fixture",ModsOnly=true,Completed=true,ListImported=true,Phase="installed"};
        service.Sessions.Add(item);
        try{
            Func<int> reopened=()=>{
                using(var dialog=new GeneralP2PDialog(service,new GeneralModState(),catalog,false)){
                    typeof(GeneralP2PDialog).GetMethod("RefreshCards",BindingFlags.Instance|BindingFlags.NonPublic)
                        .Invoke(dialog,new object[]{new Dictionary<P2PSession,P2PTransferStatus>()});
                    return dialog.Content.Controls.Find("p2p-card",true).Length;
                }
            };
            check(reopened()==0,"A complete import without outstanding actions stays hidden.");
            item.SkippedModNames=new[]{"Fixture"};
            check(reopened()==1,"Reopening shows the skipped mods even without a backup or extras.");
            item.SkippedModNames=null;item.ReceiverSkippedCount=1;
            check(reopened()==1,"A partial receipt stays visible when only the count is available.");
            item.HistoryDismissed=true;
            check(reopened()==0,"Dismissing the partial receipt hides it on reopen.");
        }finally{service.Sessions.Remove(item);}
    }
    static void CheckOffer(P2PService service,FixedCatalog catalog,Action<bool,string> check){
        var state=new GeneralModState{SelectedPreset="first",ProjectName="Demo"};
        state.List.Mods.Add(new GeneralModEntry{Id="a",Name="A"});
        state.List.Mods.Add(new GeneralModEntry{Id="b",Name="B"});
        state.List.Presets.Add(new GeneralModPreset{Id="first",Name="First",ModIds=new List<string>{"a"}});
        state.List.Presets.Add(new GeneralModPreset{Id="second",Name="Second",ModIds=new List<string>{"b"}});
        state.List.CategoryDescriptions["First"]="A";state.List.CategoryDescriptions["Second"]="B";
        var sent=new P2PSession{Deferred=true,CompareBeforePack=true,ModsOnly=true,ExportAllPresets=true,
            ExportPreset="first",SelectedMods=new[]{"a"},OfferSource=P2PService.ExportState(state,"first",new[]{"a"},true)};
        sent.OfferFingerprint=P2PService.OfferFingerprint(sent.OfferSource);
        Func<bool> matches=()=>GeneralP2PDialog.MatchesOffer(sent,state,"first",new[]{"a"},P2PService.OfferFingerprint(state));
        check(matches(),"An unchanged project reuses its open invitation.");
        sent=Safe.Json.Deserialize<P2PSession>(Safe.Json.Serialize(sent));
        state.List.CategoryDescriptions=new Dictionary<string,string>{{"Second","B"},{"First","A"}};
        state.Theme="dark";state.Language="en";state.DownloadFolder="changed";
        check(sent.OfferSource==null&&matches(),"A restarted session recognizes the same project despite dictionary order and UI changes.");
        state.List.Presets.Reverse();
        check(!matches(),"A change to preset order invalidates a persisted invitation.");
        state.List.Presets.Reverse();
        state.ChosenVariants["a"]="alternate";
        check(!matches(),"A changed variant invalidates the invitation even with identical mod IDs.");
        state.ChosenVariants.Clear();
        state.ManualUpdateMods.Add("b");
        check(!matches(),"A changed update preference invalidates the invitation.");
        state.ManualUpdateMods.Clear();
        state.List.Presets[1].Name="Renamed";
        check(!matches(),"Renaming another preset invalidates the invitation.");
        state.List.Presets[1].Name="Second";
        state.ProjectName="New name";
        check(!matches(),"The project name is compared even though the persisted state omits it.");
        state.ProjectName="Demo";
        sent.OfferFingerprint=null;
        check(!matches(),"A legacy session without a fingerprint is preserved but not automatically reused.");
        using(var dialog=new GeneralP2PDialog(service,state,catalog,false)){
            string preset;
            var all=dialog.ModpackSelection(true,out preset);
            check(preset==null&&all.SequenceEqual(new[]{"a","b"})&&P2PService.ExportState(state,preset,all,true).List.Presets.Count==2,
                "Manual ZIP export can include all presets and mods offline.");
            check(dialog.ModpackSelection(false,out preset).SequenceEqual(new[]{"a"})&&preset=="first"&&state.SelectedPreset=="first",
                "Selecting all for the ZIP does not change the P2P preset.");
        }
    }

    static void CheckConnectionPrompt(string root,string theme,string locale,Action<bool,string> check){
        const string pack="Com DLC Phantom Liberty";
        using(var prompt=GeneralP2PDialog.CreateConnectionPrompt(null,pack)){
            prompt.StartPosition=FormStartPosition.Manual;prompt.Location=new Point(-30000,-30000);prompt.Show();
            Application.DoEvents();
            var accept=prompt.Content.Controls.Find("p2p-accept-request",true).Single();
            var decline=prompt.Content.Controls.Find("p2p-decline-request",true).Single();
            var message=(RichTextBox)prompt.Content.Controls.Find("MessageText",true).Single();
            string explanation=locale=="en"?"Your friend wants to receive this pack.":"Seu amigo quer receber este pacote.";
            var end=message.GetPositionFromCharIndex(message.TextLength);
            check(accept.Size==decline.Size&&accept.Top==decline.Top&&accept.Right<decline.Left&&
                Inside(accept,prompt.Content)&&Inside(decline,prompt.Content),
                "As ações do pedido têm a mesma área, recuo e alinhamento em "+theme+"/"+locale);
            check(message.Text.Contains(explanation)&&message.Text.IndexOf('\n')>=pack.Length&&
                end.Y+message.Font.Height<=message.ClientSize.Height,
                "O nome e a mensagem do pedido aparecem completos em "+theme+"/"+locale);
            if(theme=="dark"&&locale=="pt"){
                using(var image=new Bitmap(prompt.Width,prompt.Height)){
                    prompt.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
                    image.Save(Path.Combine(root,"connection-request.png"));
                }
            }
        }
    }

    static void CheckNightCoopReview(string root,string theme,string locale,Action<bool,string> check){
        const string removable="archive/pc/mod/extra.archive",protectedPath="mods/local/info.json";
        var comparison=new P2PSyncComparison{ModsOnly=true,NightCoop=true,Extras=new[]{
            new P2PSyncExtra{Name="Extra",BackupAllowed=true,Files=new[]{new OwnedChange{Path=removable}}},
            new P2PSyncExtra{Name="Local",ReviewOnly=true,Files=new[]{new OwnedChange{Path=protectedPath}}}
        }};
        using(var prompt=new GeneralSyncReviewDialog(comparison)){
            prompt.StartPosition=FormStartPosition.Manual;
            prompt.Location=new Point(-30000,-30000);
            prompt.Show();
            Application.DoEvents();
            var available=Find<CheckedListBox>(prompt,"SyncExtraMods");
            var preserved=Find<ListBox>(prompt,"SyncExternalFiles");
            var paths=Find<TextBox>(prompt,"SyncExtraPaths");
            var backup=Find<Button>(prompt,"RemoveSelectedSyncExtras");
            check(Inside(paths,prompt.Content)&&Inside(backup,prompt.Content)&&!backup.Enabled,
                "NightCoop review shows paths and starts with no backup selected: "+theme+"/"+locale);
            preserved.SelectedIndex=0;
            check(paths.Text==protectedPath&&!(preserved is CheckedListBox)&&!backup.Enabled,
                "Protected extras have visible paths and cannot be checked: "+theme+"/"+locale);
            available.SelectedIndex=0;
            available.SetItemChecked(0,true);
            check(paths.Text==removable&&backup.Enabled&&prompt.SelectedExtras.SequenceEqual(new[]{0}),
                "Checking an eligible extra enables backup of exactly that item: "+theme+"/"+locale);
            if(theme=="dark"&&locale=="pt"){
                using(var image=new Bitmap(prompt.Width,prompt.Height)){
                    prompt.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
                    image.Save(Path.Combine(root,"nightcoop-extras.png"));
                }
            }
        }
    }

    internal static int Run(string parent){
        string root=OnlineTests.NestedRoot(parent,"p2p-ui-");Directory.CreateDirectory(root);var checks=new List<string>();
        Action<bool,string> check=(ok,text)=>{if(!ok)throw new IOException(text);checks.Add(text);};
        bool dark=GeneralStyle.Dark,red=GeneralStyle.RedTheme,black=GeneralStyle.BlackTheme,animation=GeneralStyle.AnimationsEnabled;string language=GeneralStyle.Language;
        try{
            var catalog=FixedData.Load();var state=new GeneralModState{List=GeneralModLibrary.Seed(catalog,new ModImportItem[0]),Destination=Path.Combine(root,"game")};string before=StateContents(state);
            string localGame=Path.Combine(root,"local-game"),otherGame=Path.Combine(root,"another-game");
            foreach(string game in new[]{localGame,otherGame}){
                string bin=Path.Combine(game,"bin","x64");
                Directory.CreateDirectory(bin);
                File.WriteAllText(Path.Combine(bin,"Cyberpunk2077.exe"),"fixture");
            }
            var foundGames=new List<string>{localGame};
            using(var service=new P2PService(Path.Combine(root,"private"),Path.Combine(root,"transport"),true)){
                CheckOffer(service,catalog,check);
                CheckPartialHistory(service,catalog,check);
                foreach(string theme in new[]{"light","light-red","dark","black"})foreach(string locale in new[]{"pt","en"}){
                    GeneralStyle.UseTheme(theme);GeneralStyle.Language=locale;GeneralStyle.AnimationsEnabled=false;
                    CheckConnectionPrompt(root,theme,locale,check);
                    CheckNightCoopReview(root,theme,locale,check);
                    using(var dialog=new GeneralP2PDialog(service,state,catalog,false,()=>System.Threading.Tasks.Task.FromResult(foundGames))){
                        dialog.ShowInTaskbar=false;dialog.StartPosition=FormStartPosition.Manual;dialog.Location=new Point(-30000,-30000);dialog.Show();
                        // The test supplies the transfer status explicitly.
                        ((Timer)typeof(GeneralP2PDialog).GetField("timer",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(dialog)).Stop();
                        Application.DoEvents();
                        var input=Find<TextBox>(dialog,"p2p-input");var output=Find<TextBox>(dialog,"p2p-output");var destination=Find<TextBox>(dialog,"p2p-destination");var connect=Find<Button>(dialog,"p2p-connect");
                        check(output.ReadOnly&&!input.ReadOnly&&input.MaxLength==12000,"Link de envio protegido e link recebido editável/limitado: "+theme+locale);
                        check(!Find<Button>(dialog,"p2p-copy").Enabled,"Empty invitation is not copyable: "+theme+locale);
                        var generate=Find<Button>(dialog,"modpack-generate");check(generate.Enabled&&!service.Engine.Running,"Offline modpack generation is available without a running P2P engine: "+theme+locale);
                        check(!connect.Enabled&&dialog.Content.Controls.Find("p2p-pause",true).Length==0&&!destination.Visible,"Estado inicial oferece Conectar sem lista de sessões ou pausa vazia: "+theme+locale);
                        check(dialog.Content.Controls.Find("p2p-send-configs",true).Length==0&&dialog.Content.Controls.Find("p2p-send-purpose",true).Length==0,
                            "O convite usa apenas os arquivos instalados dos mods: "+theme+locale);
                        check(!Children(dialog.Content).OfType<ListBox>().Any(),"Nenhuma lista adicional ao abrir: "+theme+locale);
                        var offered=new P2PInvite{Device=String.Join("-",Enumerable.Repeat("AAAAAAA",8)),Folder="ml-"+new string('a',32),ManifestHash=new string('b',64),Kind="offer",Name="Pacote do amigo",Mode="installed-zip",Size=1024};input.Text=offered.Encode();output.Text=offered.Encode();Application.DoEvents();
                        check(destination.Visible&&destination.ReadOnly&&Find<Button>(dialog,"p2p-folder").Enabled,"Colar convite mostra destino local e escolha de pasta antes de conectar: "+theme+locale);
                        var folderHint=Find<Label>(dialog,"p2p-folder-hint");
                        offered.SuggestedFolder=Directory.CreateDirectory(Path.Combine(root,"suggested")).FullName;
                        input.Text=offered.Encode();Application.DoEvents();
                        check(destination.Text==offered.SuggestedFolder&&!folderHint.Visible,
                            "Convite preenche uma pasta válida neste PC: "+theme+locale);
                        string manual=Directory.CreateDirectory(Path.Combine(root,"manual")).FullName;
                        destination.Text=manual;
                        typeof(GeneralP2PDialog).GetMethod("UpdateActions",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(dialog,null);
                        check(destination.Text==manual,"Atualizar a tela preserva a escolha manual: "+theme+locale);
                        offered.SuggestedFolder=Path.Combine(root,"missing");
                        input.Text=offered.Encode();Application.DoEvents();
                        check(destination.Text.Length==0&&folderHint.Visible&&Inside(folderHint,dialog.Content),
                            "Novo convite com pasta indisponível deixa o destino vazio: "+theme+locale);
                        offered.SuggestedFolder=null;offered.PrivateFolder=true;input.Text=offered.Encode();Application.DoEvents();
                        check(folderHint.Visible&&folderHint.Text.Contains(locale=="pt"?"pasta pessoal":"personal folder")&&destination.Text.Length==0,
                            "Pasta pessoal vira aviso e não preenche o destino: "+theme+locale);
                        offered.PrivateFolder=false;input.Text=offered.Encode();Application.DoEvents();
                        check(!folderHint.Visible&&destination.Text.Length==0,"Convite legado mantém o seletor local sem sugestão: "+theme+locale);
                        if(theme=="light"&&locale=="pt"){
                            string configured=state.Destination;
                            state.Destination=localGame;
                            state.TemplateId=GeneralProjectStore.CyberpunkTemplate;
                            offered.SuggestedFolder=otherGame;
                            input.Text=offered.Encode();Application.DoEvents();
                            check(destination.Text==localGame,"Convite antigo usa primeiro a instalação configurada no projeto Cyberpunk.");
                            offered.Game=P2PInvite.CyberpunkGame;
                            offered.SuggestedFolder=manual;
                            input.Text=offered.Encode();Application.DoEvents();
                            check(destination.Text==localGame,"Convite Cyberpunk não aceita uma pasta genérica no lugar da instalação.");
                            var validate=typeof(GeneralP2PDialog).GetMethod("CheckedDestination",BindingFlags.Instance|BindingFlags.NonPublic);
                            bool rejected=false;
                            try{validate.Invoke(dialog,new object[]{manual,offered});}
                            catch(TargetInvocationException ex){rejected=ex.InnerException is IOException;}
                            check(rejected&&(string)validate.Invoke(dialog,new object[]{localGame,offered})==localGame,
                                "A escolha manual rejeita uma pasta sem o executável e aceita a raiz correta.");
                            state.TemplateId=null;
                            state.Destination=configured;
                            offered.SuggestedFolder=null;
                            input.Text=offered.Encode();Application.DoEvents();
                            check(destination.Text==localGame,"Uma única instalação detectada no PC é preenchida sem depender da pasta do anfitrião. "+destination.Text+" / "+folderHint.Text);
                            foundGames.Add(otherGame);
                            offered.PrivateFolder=true;
                            input.Text=offered.Encode();Application.DoEvents();
                            check(destination.Text.Length==0&&folderHint.Text.Contains("executável"),
                                "Com duas instalações detectadas, o app pede para o usuário escolher.");
                            offered.Game="generic";
                            offered.PrivateFolder=false;
                            offered.SuggestedFolder=manual;
                            input.Text=offered.Encode();Application.DoEvents();
                            check(destination.Text==manual,"Pacotes genéricos continuam aceitando a pasta local sugerida.");
                            offered.Game=null;
                            offered.SuggestedFolder=null;
                            input.Text=offered.Encode();Application.DoEvents();
                        }
                        using(var image=new Bitmap(dialog.Width,dialog.Height)){dialog.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));image.Save(Path.Combine(root,"layout-"+theme+"-"+locale+".png"),System.Drawing.Imaging.ImageFormat.Png);}
                        Safe.WriteJson(Path.Combine(root,"layout.json"),Children(dialog.Content).Where(c=>!String.IsNullOrEmpty(c.Name)||c is TableLayoutPanel).Select(c=>new{Name=c.Name,Type=c.GetType().Name,Bounds=c.Bounds.ToString(),Parent=c.Parent.ClientRectangle.ToString()}).ToArray());
                        foreach(Control control in new Control[]{input,output,destination,connect,generate,Find<Button>(dialog,"p2p-folder"),Find<Button>(dialog,"p2p-copy"),Find<Label>(dialog,"p2p-status")})check(!control.Visible||Inside(control,dialog.Content),"Controle sem recorte: "+control.Name+theme+locale);
                        check(input.Parent is GeneralSurface&&output.Parent is GeneralSurface&&input.Width>300&&output.Width>300&&!input.Multiline&&!output.Multiline&&input.Parent.Height<=56&&output.Parent.Height<=56,"Campos de links usam superfícies e largura legível: "+theme+locale);
                        var copy=Find<Button>(dialog,"p2p-copy");check(copy.Parent==output.Parent&&copy.Left>=output.Right&&copy.Right<=copy.Parent.ClientSize.Width-16&&copy.Top>=6&&copy.Bottom<=copy.Parent.ClientSize.Height-6,"Copy action shares the send field surface without covering text: "+theme+locale);
                        check(!copy.Enabled,"Text without a matching host session cannot be copied by the invite action: "+theme+locale);
                        var coverage=PackCoverage.Build(Enumerable.Range(0,20).Select(i=>new GeneralModEntry{Id=i.ToString(),Category=i<17?"Main":i<19?"Cars":"FPV"}),m=>Int32.Parse(m.Id)<17,"Uncategorized");
                        using(var bar=new GeneralProgress{Size=new Size(640,44),Value=85,Caption="17 / 20",Segments=coverage})using(var image=new Bitmap(640,44)){bar.BackColor=GeneralStyle.Surface;bar.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));image.Save(Path.Combine(root,"coverage-"+theme+"-"+locale+".png"),System.Drawing.Imaging.ImageFormat.Png);}
                        input.Clear();
                        var incoming=new P2PSession{Id=offered.Folder,Name=offered.Name,Hash=offered.ManifestHash,Mode="installed-zip",Size=1024,Peer=offered.Device,Automatic=true,Deferred=true,PayloadHash=offered.ManifestHash};
                        var outgoing=new P2PSession{Id="ml-"+new string('c',32),Name="Project export",Hash=offered.ManifestHash,Sender=true,Lifecycle=true,Mode="installed-zip",Size=1024,
                            Recipients=new[]{new P2PRecipient{Device=offered.Device}}};
                        var views=new Dictionary<P2PSession,P2PTransferStatus>{
                            {incoming,new P2PTransferStatus{Percent=40,RemotePaused=true}},
                            {outgoing,new P2PTransferStatus{Recipients=new[]{
                                new P2PRecipientProgress{Caption="Friend 1",Percent=100,Finished=true},
                                new P2PRecipientProgress{Caption="Friend 2",Percent=55}}}}
                        };
                        service.Sessions.Add(outgoing);service.Sessions.Add(incoming);
                        var refresh=typeof(GeneralP2PDialog).GetMethod("RefreshCards",BindingFlags.Instance|BindingFlags.NonPublic);
                        Action update=()=>{Application.DoEvents();refresh.Invoke(dialog,new object[]{views});dialog.PerformLayout();};
                        update();
                        var cards=Children(dialog.Content).Where(control=>control.Name=="p2p-card").ToArray();
                        check(cards.Length==2&&cards[0] is GeneralSurface&&cards[1] is GeneralSurface,"Envio e recebimento aparecem juntos em molduras separadas: "+theme+locale);
                        var outgoingBar=Find<GeneralProgress>(cards[0],"p2p-progress");
                        check(Children(cards[0]).OfType<GeneralProgress>().Count()==1&&outgoingBar.Value==55&&outgoingBar.Caption=="Friend 2",
                            "O cartão usa uma barra e prioriza o destinatário ainda recebendo: "+theme+locale);
                        var pause=Find<Button>(cards[1],"p2p-pause");
                        check(pause.AccessibleName==(locale=="pt"?"Pausado pelo amigo":"Paused by friend")&&!pause.Enabled,"Pausa remota não oferece destravar o amigo: "+theme+locale);
                        incoming.Paused=true;update();
                        check(pause.AccessibleName==(locale=="pt"?"Retomar":"Resume"),"Quem pausou pode retomar sua própria pausa: "+theme+locale);
                        incoming.Paused=false;incoming.Stage="install";incoming.Phase="installing";
                        incoming.InstallProgress=new P2PInstallProgress(true,2,5,"mods/example");
                        update();
                        var active=Find<GeneralProgress>(cards[1],"p2p-progress");
                        check(active.Visible&&!pause.Visible&&active.Value==40&&Find<Label>(cards[1],"p2p-transfer-status").Text=="mods/example",
                            "Instalação mantém a barra com a etapa, o progresso e o arquivo: "+theme+locale);
                        incoming.Completed=true;incoming.Stage=null;incoming.Phase="installed";
                        update();
                        check(!pause.Visible&&active.Width==active.Parent.ClientSize.Width&&active.Value==100,
                            "Conclusão usa uma única barra na largura disponível: "+theme+locale);
                        incoming.ListImported=true;incoming.ModsOutsidePack=2;
                        update();
                        var status=Find<Label>(cards[1],"p2p-transfer-status");
                        check(status.Text.Contains(locale=="pt"?"Mods fora do pacote":"Mods outside the pack")&&status.Text.EndsWith("2"),
                            "An incomplete pack identifies the missing count: "+theme+locale);
                        incoming.ModsOnly=true;update();
                        check(status.Text.Contains(locale=="pt"?"Itens só no catálogo: 2":"Catalog-only items: 2"),
                            "A complete mods-only transfer distinguishes catalog entries without installed files: "+theme+locale);
                        incoming.ModsOnly=false;incoming.ModsOutsidePack=0;
                        update();
                        check(status.Text==GeneralP2PDialog.InstalledMessage,"Verified install and saved project show readiness: "+theme+locale);
                        incoming.SyncBackupAvailable=true;update();
                        check(Find<Button>(cards[1],"p2p-restore-backup").Visible,
                            "The received transfer offers restore when its backup exists: "+theme+locale);
                        incoming.SyncBackupAvailable=false;
                        incoming.ListImported=false;incoming.ModsOutsidePack=null;
                        update();
                        var viewport=Find<GeneralScrollView>(dialog,"p2p-cards");
                        Rectangle field=Position(output.Parent,dialog.Content);
                        Rectangle received=Position(input.Parent,dialog.Content);
                        Rectangle actions=Position(connect.Parent,dialog.Content);
                        Rectangle frame=Position(cards[0],dialog.Content);
                        check(field.Left==received.Left&&field.Right==received.Right&&frame.Left==field.Left&&frame.Right==field.Right&&connect.Parent==generate.Parent&&Position(connect,dialog.Content).Right==field.Right,
                            "Fields, rightmost action and transfer cards share the visible edges: "+theme+locale);
                        check(actions.Top-received.Bottom==frame.Top-actions.Bottom&&Position(connect,dialog.Content).Top==Position(generate,dialog.Content).Top,
                            "Action row is evenly spaced and buttons share the same baseline: "+theme+locale);
                        if(!viewport.Bar.Visible)check(dialog.Content.ClientSize.Height-Position(cards[1],dialog.Content).Bottom==field.Left,
                            "Bottom inset matches the side inset with fully visible cards: "+theme+locale);
                        var sendStatus=Find<Label>(cards[0],"p2p-transfer-status");
                        outgoing.Completed=true;
                        outgoing.Recipients[0].Phase="discarded";update();
                        check(!outgoingBar.Visible&&sendStatus.Text.Contains(locale=="pt"?"descartou":"discarded"),
                            "A discarded download is not a successful delivery: "+theme+locale);
                        outgoing.Recipients=new[]{outgoing.Recipients[0],new P2PRecipient{Phase="installed"}};update();
                        check(!outgoingBar.Visible&&sendStatus.Text.Contains(locale=="pt"?"confirmadas: 1":"installations: 1")&&
                            sendStatus.Text.EndsWith(": 1"),"Mixed receipts distinguish installations from discards: "+theme+locale);
                        outgoing.Recipients=new[]{outgoing.Recipients[0]};
                        outgoing.Recipients[0].Phase=null;
                        outgoing.Completed=false;update();
                        if(theme=="black"&&locale=="en"){
                            foreach(int i in Enumerable.Range(1,10))service.Sessions.Add(new P2PSession{Id="ml-"+i.ToString("x32"),Name="Transfer "+i,Mode="installed-zip"});
                            update();
                            var frameWithScroll=Position(cards[0],dialog.Content);
                            check(viewport.Bar.Visible&&frameWithScroll.Left==field.Left&&frameWithScroll.Right==field.Right,
                                "Overflow places the scrollbar in the gutter without moving the card edges. "+frameWithScroll+" vs "+field+" rail="+viewport.Bar.Visible+" limit="+viewport.Bar.Limit+" count="+service.Sessions.Count+" height="+viewport.Height);
                            viewport.Bar.MoveTo(viewport.Bar.Limit);Application.DoEvents();
                            var lastCard=Children(viewport.Content).Last(c=>c.Name=="p2p-card");
                            check(dialog.Content.ClientSize.Height-Position(lastCard,dialog.Content).Bottom==field.Left,
                                "The last transfer keeps the bottom inset at the scroll limit.");
                            service.Sessions.RemoveRange(2,10);update();
                            var dismiss=Find<Button>(cards[0],"p2p-dismiss");
                            check(dismiss.Visible&&dismiss.Enabled&&Inside(dismiss,cards[0]),"An active send can be canceled from an unclipped X.");
                            outgoing.Completed=true;
                            update();
                            check(dismiss.Visible&&Inside(dismiss,cards[0]),"The completed send shows an unclipped X.");
                            using(var image=new Bitmap(dialog.Width,dialog.Height)){
                                dialog.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
                                image.Save(Path.Combine(root,"completed-send.png"),System.Drawing.Imaging.ImageFormat.Png);
                            }
                            dismiss.PerformClick();
                            DateTime deadline=DateTime.UtcNow.AddSeconds(4);
                            while(!cards[0].IsDisposed&&DateTime.UtcNow<deadline){
                                Application.DoEvents();
                                System.Threading.Thread.Sleep(10);
                            }
                            check(cards[0].IsDisposed&&!cards[1].IsDisposed,"The X removes only the completed send card.");
                            using(var reopened=new P2PService(service.Root,service.Store,true))
                                check(reopened.SnapshotSessions().Single(session=>session.Id==outgoing.Id).HistoryDismissed,
                                    "The completed send stays removed after reopening.");
                            var activeSend=new P2PSession{Id="ml-"+new string('d',32),Name="Active export",Hash=offered.ManifestHash,Sender=true,Lifecycle=true,Mode="installed-zip",Size=1024,
                                Stage="Preparing pack",Recipients=new[]{new P2PRecipient{Device=offered.Device}}};
                            service.Sessions.Add(activeSend);
                            update();
                            var activeCard=Children(viewport.Content).Single(c=>c.Name=="p2p-card"&&c.AccessibleName==activeSend.ToString());
                            activeSend.CompareBeforePack=true;activeSend.Deferred=true;activeSend.Automatic=true;activeSend.Size=0;
                            activeSend.SyncProgress=new P2PSyncProgress{Done=3,Total=10};
                            var remoteCheck=new P2PSyncProgress{Done=2,Total=5};
                            views[activeSend]=new P2PTransferStatus{Connected=true,Accepted=true,
                                Recipients=new[]{P2PService.ComparisonBar(remoteCheck,false)}};
                            activeSend.Recipients[0].SyncChoicePhase="comparing";update();
                            var friendCheck=Find<GeneralProgress>(activeCard,"p2p-progress");
                            check(Children(activeCard).OfType<GeneralProgress>().Count()==1&&
                                friendCheck.Visible&&friendCheck.Value==40&&friendCheck.Caption.StartsWith("Receiver")&&
                                !Find<Button>(activeCard,"p2p-pause").Visible,
                                "The host sees the active receiver check on one bar with no transfer controls before the pack exists.");
                            check(Find<Label>(activeCard,"p2p-transfer-status").Text.Contains(locale=="pt"?"Conferindo arquivos":"Checking files"),
                                "A receiver comparison does not imply they have confirmed a choice.");
                            activeSend.Error="Pacote incompleto";update();
                            check(!friendCheck.Visible&&Find<Label>(activeCard,"p2p-transfer-status").Text==activeSend.Error,
                                "A failed sender preparation hides the stale remote comparison.");
                            activeSend.Error=null;
                            activeSend.SyncProgress=null;
                            activeSend.Recipients[0].SyncChoicePhase="choice_sent";update();
                            check(friendCheck.Visible&&friendCheck.Caption.StartsWith("Host (you)")&&friendCheck.Indeterminate,
                                "The same bar returns to the host when the receiver submits the choice.");
                            check(Find<Label>(activeCard,"p2p-transfer-status").Text.Contains(locale=="pt"?"confirmou":"confirmed"),
                                "The sender card distinguishes submitted choice from waiting for input.");
                            activeSend.PayloadHash=offered.ManifestHash;
                            activeSend.Recipients[0].Phase="installing";
                            views[activeSend].Recipients=new[]{
                                new P2PRecipientProgress{Caption="Friend 1 · Verifying pack · 0/7",Percent=0,Finished=true}
                            };
                            update();
                            check(friendCheck.Visible&&friendCheck.Value==100&&friendCheck.Caption=="Pack prepared",
                                "The sender sees preparation complete on the single bar.");
                            update();
                            check(friendCheck.Visible&&friendCheck.Value==0&&friendCheck.Caption=="Friend 1 · Verifying pack · 0/7"&&
                                Children(activeCard).OfType<GeneralProgress>().Count()==1,
                                "The sender's bar restarts as the friend begins verifying the received pack.");
                            activeSend.PayloadHash=null;
                            activeSend.Recipients[0].Phase=null;
                            activeSend.CompareBeforePack=false;activeSend.Deferred=false;activeSend.Automatic=false;activeSend.Size=1024;
                            Find<Button>(activeCard,"p2p-dismiss").PerformClick();
                            deadline=DateTime.UtcNow.AddSeconds(4);
                            while(!activeCard.IsDisposed&&DateTime.UtcNow<deadline){
                                Application.DoEvents();
                                System.Threading.Thread.Sleep(10);
                            }
                            check(activeCard.IsDisposed&&!cards[1].IsDisposed&&!incoming.Discarded,"Canceling preparation removes only the selected send.");
                            using(var reopened=new P2PService(service.Root,service.Store,true))
                                check(reopened.SnapshotSessions().Single(session=>session.Id==activeSend.Id).Discarded,
                                    "An interrupted canceled send cannot resume on reopen.");
                        }
                        incoming.Completed=false;incoming.Phase=null;incoming.PayloadHash=null;incoming.Size=0;incoming.Deferred=true;incoming.Lifecycle=true;incoming.CompareBeforePack=true;
                        views[incoming].Connected=false;views[incoming].Accepted=false;views[incoming].RemotePaused=false;views[incoming].Percent=0;
                        update();
                        check(!Find<Button>(cards[1],"p2p-update").Enabled&&Find<Label>(cards[1],"p2p-transfer-status").Text.Contains(locale=="pt"?"Conectando":"Connecting"),"Pending connection has an explicit status.");
                        var cardMap=(System.Collections.IDictionary)typeof(GeneralP2PDialog).GetField("cards",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(dialog);
                        var receiveCard=cardMap[incoming];
                        receiveCard.GetType().GetField("waitingSince",BindingFlags.Instance|BindingFlags.NonPublic).SetValue(receiveCard,DateTime.UtcNow.AddSeconds(-31));
                        var receiveStatus=Find<Label>(cards[1],"p2p-transfer-status");
                        update();
                        check(receiveStatus.Text.Contains(locale=="pt"?"Ainda tentando":"Still trying"),"A demora mantém a tentativa aberta: "+theme+locale);
                        views[incoming].HostDecision=P2PService.HostWaiting;update();
                        check(receiveStatus.Text.Contains(locale=="pt"?"decisão do anfitrião":"host to decide"),"O receptor vê que o pedido foi recebido: "+theme+locale);
                        views[incoming].HostDecision=P2PService.HostDeclined;update();
                        check(receiveStatus.Text.Contains(locale=="pt"?"recusou":"declined")&&!Find<Button>(cards[1],"p2p-full").Enabled,
                            "Recusa fica explícita sem liberar a transferência: "+theme+locale);
                        views[incoming].HostDecision=P2PService.HostApproved;update();
                        check(receiveStatus.Text.Contains(locale=="pt"?"Finalizando":"Finishing")&&!Find<Button>(cards[1],"p2p-full").Enabled,
                            "Aceite confirmado fica visível enquanto a conexão termina: "+theme+locale);
                        views[incoming].Connected=true;views[incoming].Accepted=true;
                        incoming.CreatedUtc=DateTime.UtcNow.AddSeconds(-5).ToString("o");
                        incoming.ConnectedUtc=DateTime.UtcNow.ToString("o");
                        update();
                        var connection=Find<Control>(cards[1],"p2p-connection");
                        var dates=Find<Label>(cards[1],"p2p-dates");
                        check(connection.AccessibleName.StartsWith(locale=="pt"?"Conectado":"Connected")&&
                            dates.Visible&&dates.Text.StartsWith(locale=="pt"?"Primeira conexão":"First connected"),
                            "Live connection and time are identified: "+theme+locale);
                        var tips=(ToolTip)typeof(GeneralP2PDialog).GetField("tips",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(dialog);
                        check(tips.GetToolTip(connection).Contains(dates.Text),"Connection hover includes the observed date: "+theme+locale);
                        views[incoming].Connected=false;incoming.DisconnectedUtc=DateTime.UtcNow.ToString("o");
                        update();
                        check(connection.AccessibleName.StartsWith(locale=="pt"?"Desconectado":"Disconnected")&&
                            tips.GetToolTip(connection).Contains(locale=="pt"?"Última desconexão":"Last disconnected"),
                            "Disconnected peer and disconnection time are identified: "+theme+locale);
                        check(receiveStatus.Text.Contains(locale=="pt"?"reconectar":"Reconnecting")&&!active.Visible&&
                            !Find<Button>(cards[1],"p2p-full").Enabled&&!Find<Button>(cards[1],"p2p-update").Enabled,
                            "An earlier approval does not show a working download choice or live scan after a disconnect: "+theme+locale);
                        views[incoming].Connected=true;
                        update();
                        var updateMods=Find<Button>(cards[1],"p2p-update");
                        var fullPack=Find<Button>(cards[1],"p2p-full");
                        check(updateMods.Visible&&updateMods.Enabled&&fullPack.Visible&&fullPack.Enabled,
                            "After connecting, both choices are immediately visible before the host preview arrives: "+theme+locale);
                        incoming.AutoSyncOnClean=true;update();
                        check(!updateMods.Visible&&!fullPack.Visible&&receiveStatus.Text.Contains(locale=="pt"?"verificação do anfitrião":"host to finish checking"),
                            "Automatic pairing waits for the host without asking for a hidden choice: "+theme+locale);
                        incoming.AutoSyncOnClean=false;
                        views[incoming].HostDecision=P2PService.HostSourceUnavailable;update();
                        check(!active.Visible&&!updateMods.Enabled&&!fullPack.Enabled&&receiveStatus.Text.Contains(locale=="pt"?"projeto de origem":"source project"),
                            "The host must reopen the project before a download can be chosen: "+theme+locale);
                        views[incoming].HostDecision=P2PService.HostPreparationPaused;update();
                        check(!active.Visible&&!fullPack.Enabled&&receiveStatus.Text.Contains(locale=="pt"?"pausado":"paused"),
                            "Paused host preparation takes precedence over a connected transport: "+theme+locale);
                        views[incoming].HostDecision=P2PService.HostPreparationFailed;update();
                        check(!active.Visible&&!fullPack.Enabled&&receiveStatus.Text.Contains(locale=="pt"?"Falha":"failed"),
                            "A failure on the host stops the receiver progress and disables the download choice.");
                        views[incoming].Connected=false;update();
                        check(!active.Visible&&!fullPack.Enabled&&receiveStatus.Text.Contains(locale=="pt"?"Falha":"failed"),
                            "Losing contact after a host failure does not claim a choice was saved: "+theme+locale);
                        views[incoming].Connected=true;
                        views[incoming].HostDecision=P2PService.HostApproved;
                        update();
                        check(updateMods.Enabled&&fullPack.Enabled&&active.Visible&&active.Indeterminate,
                            "A successful host retry unblocks the connected recipient: "+theme+locale);
                        incoming.SyncMode=2;
                        views[incoming].HostScan=new P2PSyncProgress{Done=3,Total=10};
                        update();
                        check(active.Visible&&!active.Indeterminate&&active.Value==30&&active.Caption.Contains("3/10"),
                            "The receiver displays the sender's scan with one determinate bar: "+theme+locale);
                        views[incoming].HostScan=new P2PSyncProgress{Done=62,Total=100,Packing=true};
                        views[incoming].HostDecision=P2PService.HostPreparing;
                        update();
                        check(active.Visible&&active.Value==62&&!active.Caption.Contains("62/100"),
                            "The same receiver bar shows actual package preparation: "+theme+locale);
                        views[incoming].PackIndexed=true;update();
                        check(active.Visible&&!active.Indeterminate&&active.Value==0&&pause.Visible&&
                            active.Caption==(locale=="pt"?"Recebimento do pacote":"Pack download")&&
                            incoming.Size==0&&incoming.PayloadHash==null,
                            "An indexed ZIP enables the download bar and pause before ready.json: "+theme+locale);
                        views[incoming].Percent=13;update();
                        incoming.Paused=true;update();
                        check(active.Value==13&&pause.Visible&&pause.AccessibleName==(locale=="pt"?"Retomar":"Resume"),
                            "A paused download can resume before ready.json: "+theme+locale);
                        incoming.Paused=false;views[incoming].Connected=false;views[incoming].PackIndexed=false;
                        views[incoming].Percent=0;update();
                        check(active.Visible&&active.Value==13&&active.Caption==(locale=="pt"?"Último progresso recebido":"Last download progress"),
                            "A disconnect preserves the last pre-descriptor download measurement: "+theme+locale);
                        views[incoming].Connected=true;update();
                        views[incoming].Percent=17;incoming.PayloadHash=offered.ManifestHash;
                        update();
                        check(active.Value==100&&active.Caption==(locale=="pt"?"Pacote preparado":"Pack prepared"),
                            "Preparation has a visible finish even when the first download sample has arrived: "+theme+locale);
                        update();
                        check(active.Visible&&active.Value==17&&active.Caption==(locale=="pt"?"Recebimento do pacote":"Pack download"),
                            "The same bar switches to the actual download progress: "+theme+locale);
                        views[incoming].Connected=false;views[incoming].Percent=0;update();
                        check(active.Visible&&active.Value==17&&receiveStatus.Text.Contains(locale=="pt"?"reconectar":"Reconnecting")&&
                            active.Caption==(locale=="pt"?"Último progresso recebido":"Last download progress"),
                            "A lost connection keeps the last measurement clearly labeled: "+theme+locale);
                        views[incoming].Connected=true;views[incoming].Percent=12;update();
                        check(active.Visible&&active.Value==12&&active.Caption==(locale=="pt"?"Recebimento do pacote":"Pack download"),
                            "After reconnecting the bar accepts fresh data even if a block was lost: "+theme+locale);
                        incoming.PayloadHash=null;
                        views[incoming].Percent=0;views[incoming].HostScan=null;
                        incoming.SyncMode=1;incoming.SyncProgress=new P2PSyncProgress{Done=2,Total=5,Item="mods/different.txt"};
                        update();
                        check(!updateMods.Enabled&&!fullPack.Enabled&&active.Visible&&active.Value==40&&
                            active.Caption.StartsWith(locale=="pt"?"Receptor (você)":"Receiver (you)")&&
                            Find<Label>(cards[1],"p2p-transfer-status").Text=="mods/different.txt","The receiver shows its own labeled comparison and local file: "+theme+locale);
                        views[incoming].HostScan=new P2PSyncProgress{Done=3,Total=10};
                        update();
                        check(Children(cards[1]).OfType<GeneralProgress>().Count()==1&&active.Visible&&active.Value==40&&
                            active.Caption.StartsWith(locale=="pt"?"Receptor (você)":"Receiver (you)"),
                            "An overlapping host sample does not replace the active receiver check: "+theme+locale);
                        using(var image=new Bitmap(dialog.Width,dialog.Height)){
                            dialog.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
                            image.Save(Path.Combine(root,"p2p-comparison-"+theme+"-"+locale+".png"),System.Drawing.Imaging.ImageFormat.Png);
                        }
                        incoming.Lifecycle=true;
                        outgoing.Lifecycle=true;
                        outgoing.ConnectedUtc=DateTime.UtcNow.AddHours(1).ToString("o");
                        using(var diagnostics=new GeneralP2PDiagnosticDialog(service)){
                            diagnostics.Show(dialog);
                            Application.DoEvents();
                            var sendReport=Find<Button>(diagnostics,"p2p-diagnostic-send");
                            var copyReport=Find<Button>(diagnostics,"p2p-diagnostic-copy");
                            using(var diagnosticImage=new Bitmap(diagnostics.Width,diagnostics.Height)){
                                diagnostics.DrawToBitmap(diagnosticImage,new Rectangle(Point.Empty,diagnosticImage.Size));
                                diagnosticImage.Save(Path.Combine(root,"p2p-diagnostics-"+theme+"-"+locale+".png"),System.Drawing.Imaging.ImageFormat.Png);
                            }
                            check(sendReport.Enabled,"The receiver can send a diagnostic without a web endpoint: "+theme+locale);
                            check(Inside(sendReport,diagnostics.Content)&&Inside(copyReport,diagnostics.Content),
                                "Diagnostic actions fit the dialog: "+theme+locale+" "+sendReport.Bounds+" / "+copyReport.Bounds+" in "+sendReport.Parent.ClientRectangle);
                            diagnostics.Close();
                        }
                        service.Sessions.Clear();
                        using(var image=new Bitmap(dialog.Width,dialog.Height)){dialog.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));image.Save(Path.Combine(root,"p2p-"+theme+"-"+locale+".png"),System.Drawing.Imaging.ImageFormat.Png);}dialog.Close();
                    }
                }
                check(!service.Engine.Running&&!Directory.Exists(service.Store),"Renderização não inicia rede nem cria pacotes.");check(StateContents(state)==before&&!Directory.Exists(state.Destination),"Formulário preserva estado e não toca no jogo.");
            }
            Safe.WriteJson(Path.Combine(root,"resultado-p2p-ui.json"),new{Passed=true,Tests=checks,NetworkUsed=false,RealGameTouched=false});return checks.Count;
        }finally{GeneralStyle.Dark=dark;GeneralStyle.RedTheme=red;GeneralStyle.BlackTheme=black;GeneralStyle.Language=language;GeneralStyle.AnimationsEnabled=animation;}
    }
    static string StateContents(GeneralModState state){
        return ModAuditTests.Canonical(Safe.Json.DeserializeObject(Safe.Json.Serialize(state)));
    }
    internal static void Preview(string parent){Run(parent);}
    static T Find<T>(Control root,string name)where T:Control{return Children(root).OfType<T>().Single(c=>c.Name==name);}
    static IEnumerable<Control> Children(Control root){foreach(Control child in root.Controls){yield return child;foreach(var nested in Children(child))yield return nested;}}
    static Rectangle Position(Control item,Control root){return new Rectangle(root.PointToClient(item.PointToScreen(Point.Empty)),item.Size);}
    static bool Inside(Control item,Control root){for(Control current=item;current!=root;current=current.Parent){if(current.Parent==null||!current.Parent.ClientRectangle.Contains(new Rectangle(current.Location,current.Size)))return false;}return true;}
}
