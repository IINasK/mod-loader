using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class GeneralP2PDialog : GeneralDialog, IGeneralModMessageContext {
    IEnumerable<string> IGeneralModMessageContext.ModMessageNames {get{return GeneralMessageText.NamesIn(state);}}
    const int Inset=24,Gap=16,LabelHeight=24,LinkHeight=56,ControlHeight=44;
    const int TargetHeight=LabelHeight+ControlHeight+Gap;
    readonly P2PService service;
    readonly GeneralModState state;
    readonly FixedCatalog catalog;
    readonly GeneralPicker presets=new GeneralPicker{Dock=DockStyle.Fill,Margin=Padding.Empty,Name="p2p-export-preset"};
    string ExportPreset {get{return presets.SelectedIndex<0?null:state.List.Presets[presets.SelectedIndex].Id;}}
    string[] ExportIds {get{return ExportPreset==null?state.List.Mods.Select(item=>item.Id).ToArray():state.List.Presets[presets.SelectedIndex].ModIds.ToArray();}}
    readonly bool autoStart;
    readonly Func<Task<List<string>>> findCyberpunk;
    int destinationRequest;
    bool findingDestination;
    readonly TextBox output=new TextBox{ReadOnly=true,WordWrap=false,Dock=DockStyle.Fill,BorderStyle=BorderStyle.None,Name="p2p-output"};
    readonly TextBox input=new TextBox{WordWrap=false,Dock=DockStyle.Fill,BorderStyle=BorderStyle.None,MaxLength=12000,Name="p2p-input"};
    readonly TextBox destination=new TextBox{ReadOnly=true,Dock=DockStyle.Fill,BorderStyle=BorderStyle.None,Name="p2p-destination"};
    readonly Label sendLabel=new Label{Dock=DockStyle.Fill,Margin=Padding.Empty,Font=GeneralStyle.Font(11),Name="p2p-send-label"};
    string mismatchMessage;
    readonly Label status=new Label{Dock=DockStyle.Fill,UseMnemonic=false,Name="p2p-status"};
    readonly Timer timer=new Timer{Interval=1000};
    readonly ToolTip tips=new ToolTip{UseAnimation=false,UseFading=false};
    readonly TableLayoutPanel body;
    readonly Panel targetRow;
    readonly TableLayoutPanel targetLayout;
    readonly Label folderHint=new Label{Dock=DockStyle.Fill,UseMnemonic=false,AutoEllipsis=true,Margin=Padding.Empty,Name="p2p-folder-hint"};
    readonly Panel cardStack=new Panel{BackColor=GeneralStyle.Surface};
    readonly GeneralScrollView cardScroll;
    readonly Dictionary<P2PSession,TransferCard> cards=new Dictionary<P2PSession,TransferCard>();
    readonly Button connect,choose,generate,copy;
    P2PSession offer;
    bool busy,polling,reviewingVerification;
    internal GeneralModList ReceivedList {get;private set;}
    internal bool InstallAfterReceive {get{return false;}}
    internal string InstalledReceiptId {get;private set;}
    internal string InstalledDestination {get;private set;}
    static string T(string pt,string en){return GeneralStyle.T(pt,en);}

    internal static string InstalledMessage {get{return T("Download concluído e mods instalados. Pode iniciar o jogo.",
        "Download complete and mods installed. You can start the game.");}}

    internal static bool AskUserFolders(Control dispatcher,Func<Control> owner,string[] folders){
        if(dispatcher.IsDisposed||!dispatcher.IsHandleCreated)return false;
        return (bool)dispatcher.Invoke((Func<bool>)(()=>{
            string title=T("Pastas do usuário","User folders");
            string message=T("Instalar também nestas pastas do seu usuário?","Also install into these folders in your user profile?")
                +Environment.NewLine+Environment.NewLine+String.Join(Environment.NewLine,folders);
            return GeneralDialog.Message(owner(),message,title,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes;
        }));
    }

    internal static Task<bool> AskConnection(Control dispatch,Func<Control> promptOwner,P2PService service,P2PSession session){
        var decision=new TaskCompletionSource<bool>();
        if(dispatch.IsDisposed||!dispatch.IsHandleCreated)return Task.FromResult(false);
        try{
            dispatch.BeginInvoke((Action)(()=>{
                var owner=promptOwner();
                if(owner==null||owner.IsDisposed||session.Discarded||session.Completed){decision.TrySetResult(false);return;}
                try{
                    bool official=session.OfferSource!=null&&session.OfferSource.TemplateId==GeneralProjectStore.CyberpunkTemplate;
                    bool allowPartial=!official&&!session.ModsOnly;
                    using(var dialog=CreateConnectionPrompt(owner,session.Name,allowPartial,session.ModsOnly)){
                        service.Notify();
                        bool accepted=dialog.ShowDialog(owner)==DialogResult.Yes;
                        if(accepted){
                            session.SendVerifiedOnly=allowPartial&&dialog.Content.Controls.Find("queue-errors-suppress",true).OfType<CheckBox>().Any(box=>box.Checked);
                        }
                        decision.TrySetResult(accepted);
                    }
                }catch(Exception ex){
                    OnlineDiagnostics.Record("p2p.approval",null,ex.GetType().Name);
                    decision.TrySetResult(false);
                }
            }));
        }catch(InvalidOperationException){decision.TrySetResult(false);}
        return decision.Task;
    }

    internal static GeneralDialog CreateConnectionPrompt(Control owner,string packName,bool allowPartial=false,bool modsOnly=false){
        var dialog=GeneralDialog.CreateMessage(owner,
            packName+"\r\n\r\n"+T("Seu amigo quer receber este pacote.","Your friend wants to receive this pack.")+
                (modsOnly?"\r\n"+T("Mods com falha e seus dependentes ficarão fora do envio.","Failed mods and their dependents will be omitted."):""),
            T("Conexão solicitada","Connection requested"),MessageBoxButtons.YesNo,signal:false,
            remember:allowPartial?(Action<bool>)(value=>{}):null,rememberLabel:T("Se houver falhas, enviar só os mods verificados","If verification fails, send only verified mods"),
            yesLabel:T("Aceitar","Accept"),noLabel:T("Recusar","Decline"),modNames:new[]{packName});
        var accept=(Button)dialog.AcceptButton;
        var decline=(Button)dialog.CancelButton;
        accept.Name="p2p-accept-request";decline.Name="p2p-decline-request";
        int width=Math.Max(accept.PreferredSize.Width,decline.PreferredSize.Width);
        accept.MinimumSize=decline.MinimumSize=new Size(width,44);
        dialog.AcceptButton=decline;
        return dialog;
    }

    internal GeneralP2PDialog(P2PService service,GeneralModState state,FixedCatalog catalog,bool autoStart=true,Func<Task<List<string>>> findCyberpunk=null):base(T("Modpack e compartilhamento","Modpack and sharing")){
        this.service=service;this.state=state;this.autoStart=autoStart;this.catalog=catalog;
        this.findCyberpunk=findCyberpunk??(()=>Task.Run(()=>Discovery.Find()));
        var previousChoice=service.ChooseVersion;
        var previousUpdates=service.ChooseUpdates;
        Func<int,bool?> updateChoice=count=>GeneralReceivedUpdateDialog.Ask(this,count);
        Func<ModVersionDifference,bool> versionChoice=difference=>GeneralVersionChoiceDialog.Ask(this,difference);
        service.ChooseVersion=versionChoice;service.ChooseUpdates=updateChoice;
        Disposed+=(s,e)=>{
            if(Object.ReferenceEquals(service.ChooseVersion,versionChoice))service.ChooseVersion=previousChoice;
            if(Object.ReferenceEquals(service.ChooseUpdates,updateChoice))service.ChooseUpdates=previousUpdates;
        };
        Name="p2p-dialog";Content.Margin=Padding.Empty;
        ClientSize=new Size(Math.Min(720,Screen.FromPoint(Cursor.Position).WorkingArea.Width-28),420);
        cardScroll=new GeneralScrollView(cardStack,true,reserveBarSpace:true){Name="p2p-cards"};
        int rail=cardScroll.Bar.Width;
        body=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=10,Padding=new Padding(Inset,Inset,Inset-rail,Inset),Margin=Padding.Empty};
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        // The scrollbar lives in the outer gutter, so the painted card edge stays aligned with the fields.
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,rail));
        foreach(int height in new[]{state.List.Mods.Count==0?0:ControlHeight+Gap,LabelHeight,LinkHeight+Gap,LabelHeight,LinkHeight+Gap,TargetHeight,ControlHeight,0,0,0})
            body.RowStyles.Add(new RowStyle(SizeType.Absolute,height));
        Content.Controls.Add(body);
        var presetRow=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=1,ColumnCount=2,Margin=Padding.Empty,Padding=new Padding(0,0,0,Gap)};
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        var presetLabel=Heading(T("Preset para instalar","Preset to install"));
        presetLabel.AutoSize=true;presetLabel.TextAlign=ContentAlignment.MiddleLeft;presetLabel.Margin=new Padding(0,0,12,0);
        presetRow.Controls.Add(presetLabel,0,0);presetRow.Controls.Add(presets,1,0);
        presetRow.RowStyles.Add(new RowStyle(SizeType.Absolute,ControlHeight));
        presets.AccessibleName=presetLabel.Text;
        foreach(var preset in state.List.Presets)presets.Items.Add(preset.Name);
        if(state.List.Presets.Count!=0)presets.SelectedIndex=Math.Max(0,state.List.Presets.FindIndex(p=>p.Id==state.SelectedPreset));
        body.Controls.Add(presetRow,0,0);
        presetRow.Visible=state.List.Mods.Count!=0;
        sendLabel.Text=T("Link para enviar ao amigo","Link to send to your friend");
        body.Controls.Add(sendLabel,0,1);
        var send=Field(output);send.Padding=new Padding(14,16,72,8);
        copy=GeneralStyle.Button("",CopyInvitation);IconButton(copy,"copy",T("Copiar link","Copy link"));copy.Name="p2p-copy";
        if(state.List.Mods.Count==0){sendLabel.Visible=false;send.Visible=false;body.RowStyles[1].Height=0;body.RowStyles[2].Height=0;}
        send.Controls.Add(copy);send.SizeChanged+=(s,e)=>copy.Location=new Point(send.ClientSize.Width-62,6);body.Controls.Add(send,0,2);
        body.Controls.Add(Heading(T("Link recebido do amigo","Link received from your friend")),0,3);
        var receive=Field(input);receive.Padding=new Padding(14,16,14,8);body.Controls.Add(receive,0,4);
        targetRow=new Panel{Dock=DockStyle.Fill,Margin=new Padding(0,0,0,Gap)};
        targetLayout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=3,Margin=Padding.Empty};
        targetLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));targetLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        targetLayout.RowStyles.Add(new RowStyle(SizeType.Absolute,LabelHeight));targetLayout.RowStyles.Add(new RowStyle(SizeType.Absolute,ControlHeight));
        targetLayout.RowStyles.Add(new RowStyle(SizeType.Absolute,0));
        var targetLabel=Heading(T("Instalar na pasta local","Install into local folder"));targetLayout.Controls.Add(targetLabel,0,0);targetLayout.SetColumnSpan(targetLabel,2);
        var destinationField=Field(destination);destinationField.Margin=Padding.Empty;targetLayout.Controls.Add(destinationField,0,1);
        choose=GeneralStyle.Button(T("Escolher pasta","Choose folder"),()=>{try{ChooseFolder();}catch(Exception ex){Failed(ex);}});choose.Margin=new Padding(8,0,0,0);choose.Name="p2p-folder";targetLayout.Controls.Add(choose,1,1);
        targetLayout.Controls.Add(folderHint,0,2);targetLayout.SetColumnSpan(folderHint,2);
        targetRow.Controls.Add(targetLayout);body.Controls.Add(targetRow,0,5);
        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,WrapContents=false,Margin=Padding.Empty,Name="p2p-actions"};
        connect=GeneralStyle.Button(T("Conectar","Connect"),()=>Run(Connect),true);connect.Name="p2p-connect";connect.Margin=new Padding(8,0,0,0);actions.Controls.Add(connect);
        generate=GeneralStyle.Button(T("Gerar modpack","Generate modpack"),()=>Run(GenerateModpack));generate.Name="modpack-generate";generate.Margin=Padding.Empty;actions.Controls.Add(generate);
        var diagnostics=GeneralStyle.Button(T("Diagnóstico P2P","P2P diagnostics"),ShowDiagnostics);
        diagnostics.Name="p2p-diagnostic-options";diagnostics.Margin=new Padding(8,0,0,0);actions.Controls.Add(diagnostics);
        body.Controls.Add(actions,0,6);body.Controls.Add(status,0,7);
        status.Margin=new Padding(0,Gap,0,0);
        body.Controls.Add(cardScroll,0,9);body.SetColumnSpan(cardScroll,2);
        cardStack.ClientSizeChanged+=(s,e)=>LayoutCards();
        output.TextChanged+=(s,e)=>UpdateActions();status.TextChanged+=(s,e)=>UpdateActions();
        input.TextChanged+=async(s,e)=>await FindIncomingDestination();
        presets.SelectedIndexChanged+=(s,e)=>{if(this.autoStart)Run(PrepareLink);};
        timer.Tick+=async(s,e)=>await Poll();
        FormClosing+=(s,e)=>{if(busy)e.Cancel=true;};
        FormClosed+=(s,e)=>timer.Stop();
        Disposed+=(s,e)=>{timer.Dispose();tips.Dispose();};
        GeneralStyle.Apply(this,GeneralStyle.Dark);UpdateActions();
        Shown+=async(s,e)=>{

            if(autoStart&&state.List.Mods.Count!=0)Run(PrepareLink);
            timer.Start();
            await Poll();
        };
    }

    void IconButton(Button button,string kind,string label){
        var icon=(GeneralButton)button;icon.IconKind=kind;icon.Bare=true;button.AutoSize=false;
        button.MinimumSize=new Size(44,44);button.Size=button.MinimumSize;button.Margin=Padding.Empty;
        button.AccessibleName=label;tips.SetToolTip(button,label);
    }
    static Label Heading(string text){return new Label{Text=text,Dock=DockStyle.Fill,Font=GeneralStyle.Font(11),Margin=Padding.Empty};}
    static GeneralSurface Field(Control control){var field=new GeneralSurface{Dock=DockStyle.Fill,Padding=new Padding(14,9,14,9),Margin=new Padding(0,0,0,Gap)};field.Controls.Add(control);return field;}
    void CopyInvitation(){
        Run(async()=>{
            var selected=ExportIds;
            string preset=ExportPreset;
            if(service.OpenInvitation(offer)==null||!await Task.Run(()=>MatchesOffer(offer,state,preset,selected,P2PService.OfferFingerprint(state))))
                await PrepareLink();
            if(offer==null)return;
            CopyOpenInvitation();
        });
    }

    internal static P2POutputSelection[] HostConfigCandidates(string data,string root,GeneralModState project,IEnumerable<string> selected){
        var chosen=new HashSet<string>(selected,StringComparer.Ordinal);
        chosen.IntersectWith(project.List.Mods.Select(mod=>mod.Id));
        var candidates=new List<P2POutputSelection>();
        var observed=new ModOutputIndex(data,root).Load().Files;
        foreach(var group in observed.Where(item=>ModOutputIndex.CanSend(item.Path)).GroupBy(item=>item.Path,StringComparer.OrdinalIgnoreCase)){
            var owner=group.First();
            if(group.Count()!=1||owner.Baseline||!chosen.Contains(owner.Owner))continue;
            try{
                string content=InstalledSnapshot.ReadGeneratedConfig(root,owner.Path);
                candidates.Add(new P2POutputSelection{Owner=owner.Owner,Path=owner.Path,
                    Hash=InstalledSnapshot.GeneratedConfigHash(owner.Path,content)});
            }catch(IOException){continue;}catch(UnauthorizedAccessException){continue;}
        }
        return candidates.OrderBy(item=>item.Path,StringComparer.OrdinalIgnoreCase).ToArray();
    }
    bool CopyOpenInvitation(){
        string code=service.OpenInvitation(offer);
        if(code==null)return false;
        try{
            Clipboard.SetText(code);
            service.ArmConnectionDiagnostic(offer.Id,true);
        }catch(System.Runtime.InteropServices.ExternalException ex){Failed(ex);}
        return true;
    }
    async void ShowDiagnostics(){
        if(GeneralDialog.FocusOpen<GeneralP2PDiagnosticDialog>(this))return;
        using(var dialog=new GeneralP2PDiagnosticDialog(service))await dialog.ShowModelessAsync(this);
    }
    void CopyDiagnostic(P2PSession session){
        var report=service.GetConnectionDiagnostic(session.Id);
        if(report==null)return;
        try{
            Clipboard.SetText(Safe.Json.Serialize(report));
            status.ForeColor=GeneralStyle.Foreground;
            status.Text=T("Diagnóstico copiado · ","Diagnostics copied · ")+report.Id;
        }catch(Exception ex){Failed(ex);}
    }
    void Copy(string text){if(!text.StartsWith("ML-P2P1:",StringComparison.Ordinal))return;try{Clipboard.SetText(text);}catch(Exception ex){Failed(ex);}}
    void Report(string text){if(!IsDisposed&&IsHandleCreated)BeginInvoke((Action)(()=>{if(!IsDisposed)status.Text=text;}));}
    void Failed(Exception ex){
        OnlineDiagnostics.Failure("p2p.action.failed",ex,"Concluir a operação de compartilhamento.");
        status.ForeColor=GeneralStyle.Danger;status.Text=T("Falha: ","Failed: ")+ex.Message;
        tips.SetToolTip(status,status.Text);
    }
    async void Run(Func<Task> action){
        if(busy)return;
        busy=true;UpdateActions();
        try{while(polling)await Task.Delay(40);await action();}
        catch(InstalledSnapshotReviewException ex){Failed(ex);GeneralDialog.Message(this,ex.Message,T("Conferência dos mods","Mod verification"),MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        catch(Exception ex){Failed(ex);}
        finally{busy=false;if(!IsDisposed)UpdateActions();}
        await Poll();
    }
    void UpdateActions(){
        generate.Enabled=!busy&&!service.Installing&&state.List.Mods.Count!=0;
        presets.Enabled=!busy;
        copy.Enabled=!busy&&output.Text.StartsWith("ML-P2P1:",StringComparison.Ordinal)&&service.InvitationOpen(offer);
        connect.Enabled=!busy&&!findingDestination&&!String.IsNullOrWhiteSpace(input.Text);
        choose.Enabled=!busy;
        var incoming=IncomingInvite();
        string hint="";
        if(incoming!=null&&destination.Text.Length==0){
            if(findingDestination)hint=T("Procurando o Cyberpunk 2077 neste PC…","Looking for Cyberpunk 2077 on this PC…");
            else if(IsCyberpunkOffer(incoming))hint=T("Escolha a pasta que contém o executável do Cyberpunk 2077.","Choose the folder that contains the Cyberpunk 2077 executable.");
            else if(incoming.PrivateFolder)hint=T("O anfitrião usa uma pasta pessoal. Escolha a pasta do jogo neste PC.",
                "The host uses a personal folder. Choose the game folder on this PC.");
            else if(incoming.SuggestedFolder!=null)hint=T("A pasta sugerida não está disponível neste PC. Escolha a pasta do jogo.",
                "The suggested folder is not available on this PC. Choose the game folder.");
        }
        body.SuspendLayout();
        folderHint.Text=hint;tips.SetToolTip(folderHint,hint);
        folderHint.Visible=hint.Length!=0;
        targetLayout.RowStyles[2].Height=hint.Length==0?0:LabelHeight;
        targetRow.Visible=incoming!=null;body.RowStyles[5].Height=incoming==null?0:TargetHeight+(int)targetLayout.RowStyles[2].Height;
        status.Visible=status.Text.Length!=0;body.RowStyles[7].Height=status.Text.Length==0?0:Gap+42;
        body.ResumeLayout(false);
        FitCards();
    }
    void FitCards(){
        int chrome=HeaderHeight+Padding.Vertical+body.Padding.Vertical+(int)body.RowStyles.Cast<RowStyle>().Take(8).Sum(row=>row.Height);
        int maximum=Screen.FromControl(this).WorkingArea.Height-32;
        int shown=Math.Min(cardStack.MinimumSize.Height,Math.Max(0,maximum-chrome-Gap));
        int gap=shown==0?0:Gap;
        cardScroll.Visible=shown>0;
        body.RowStyles[8].Height=gap;body.RowStyles[9].Height=shown;
        int height=chrome+gap+shown;
        if(ClientSize.Height!=height){
            ClientSize=new Size(ClientSize.Width,height);
            if(Visible&&Location.X>-20000){
                var area=Screen.FromControl(this).WorkingArea;
                if(Bottom>area.Bottom-12)Top=Math.Max(area.Top+12,area.Bottom-12-Height);
            }
        }
        body.PerformLayout();
        cardScroll.RefreshScroll();
    }
    void LayoutCards(){
        int top=0;
        foreach(TransferCard card in cards.Values.OrderBy(c=>c.Order)){
            card.Frame.SetBounds(0,top,cardStack.ClientSize.Width,card.Height);
            top+=card.Height+Gap;
        }
        int height=Math.Max(0,top-Gap);
        if(cardStack.MinimumSize.Height!=height)cardStack.MinimumSize=new Size(0,height);
    }
    void RefreshCards(Dictionary<P2PSession,P2PTransferStatus> views){
        var sessions=service.SnapshotSessions();
        var latestSent=sessions.LastOrDefault(s=>s.Sender&&s.Completed);
        cardStack.SuspendLayout();
        int order=0;
        foreach(var session in sessions){
            if(session.Discarded||session.HistoryDismissed||session.Mode!="installed-zip")continue;
            if(session.Sender&&session.Peer==null&&session.Recipients.Length==0)continue;
            if(session.Completed&&!cards.ContainsKey(session)&&(session.Sender?session!=latestSent:session.ListImported&&!session.SyncBackupAvailable))continue;
            TransferCard card;
            if(!cards.TryGetValue(session,out card)){
                card=new TransferCard(this,session);
                cards.Add(session,card);cardStack.Controls.Add(card.Frame);
                GeneralStyle.Apply(card.Frame,GeneralStyle.Dark);
            }
            card.Order=order++;
            P2PTransferStatus view;
            views.TryGetValue(session,out view);
            card.Refresh(view);
        }
        foreach(var session in cards.Keys.Where(s=>s.Discarded||s.HistoryDismissed||!sessions.Contains(s)).ToArray()){
            cards[session].Frame.Dispose();cards.Remove(session);
        }
        LayoutCards();
        cardStack.ResumeLayout(false);
        FitCards();
    }
    P2PInvite IncomingInvite(){
        try{var invite=P2PInvite.Decode(input.Text);return invite.Kind=="offer"?invite:null;}
        catch(IOException){return null;}
    }
    bool IsCyberpunkOffer(P2PInvite invite){
        return invite!=null&&(invite.Game==P2PInvite.CyberpunkGame||
            (invite.Game==null&&state.TemplateId==GeneralProjectStore.CyberpunkTemplate));
    }

    async Task FindIncomingDestination(){
        int request=++destinationRequest;
        var incoming=IncomingInvite();
        string suggested=incoming==null?null:incoming.LocalSuggestedFolder();
        bool cyberpunk=IsCyberpunkOffer(incoming);
        destination.Text=(cyberpunk
            ? P2PInvite.CyberpunkFolder(state.Destination)??P2PInvite.CyberpunkFolder(suggested)
            : suggested)??"";
        findingDestination=cyberpunk&&destination.Text.Length==0;
        UpdateActions();
        if(!findingDestination)return;
        string found=null;
        try{
            var folders=(await findCyberpunk()).Select(P2PInvite.CyberpunkFolder)
                .Where(folder=>folder!=null).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if(folders.Length==1)found=folders[0];
        }catch(Exception ex){OnlineDiagnostics.Record("p2p.destination.lookup",null,ex.GetType().Name);}
        if(IsDisposed||request!=destinationRequest)return;
        if(destination.Text.Length==0&&found!=null)destination.Text=found;
        findingDestination=false;
        UpdateActions();
    }

    string CheckedDestination(string path,P2PInvite incoming){
        string folder=WindowsFolderPicker.InstallationPath(path);
        if(IsCyberpunkOffer(incoming)&&P2PInvite.CyberpunkFolder(folder)==null)
            throw new IOException(T("Escolha a pasta do Cyberpunk 2077 que contém bin\\x64\\Cyberpunk2077.exe.",
                "Choose the Cyberpunk 2077 folder containing bin\\x64\\Cyberpunk2077.exe."));
        return folder;
    }

    void ChooseFolder(){
        string selected=WindowsFolderPicker.Choose(this,T("Pasta de instalação","Installation folder"),destination.Text);
        if(selected==null)return;
        destination.Text=CheckedDestination(selected,IncomingInvite());
        UpdateActions();
    }
    internal static bool MatchesOffer(P2PSession session,GeneralModState project,string preset,string[] selected,string fingerprint){
        return session.Deferred&&session.CompareBeforePack&&session.ModsOnly&&session.ExportAllPresets&&
            session.ExportPreset==(preset??project.SelectedPreset)&&session.SelectedMods!=null&&
            String.Equals(session.Destination,project.Destination,StringComparison.OrdinalIgnoreCase)&&
            session.SelectedMods.SequenceEqual(selected)&&session.OfferFingerprint!=null&&session.OfferFingerprint==fingerprint;
    }
    async Task PrepareLink(){
        var selected=ExportIds;
        string preset=ExportPreset;
        sendLabel.Text=T("Link para enviar ao amigo","Link to send to your friend");
        if(selected.Length==0){offer=null;output.Clear();return;}
        output.Text=T("Iniciando conexão…","Starting connection…");
        try{if(!service.Engine.Running)await Task.Run(()=>service.Start(Report));}
        catch{output.Clear();throw;}
        var sessions=service.SnapshotSessions().Where(service.InvitationOpen).ToArray();
        offer=sessions.Length==0?null:await Task.Run(()=>{
            var snapshot=P2PService.ExportState(state,null,null,true);
            string fingerprint=P2PService.OfferFingerprint(snapshot);
            var match=sessions.LastOrDefault(s=>MatchesOffer(s,snapshot,preset,selected,fingerprint));
            if(match!=null&&match.OfferSource==null)match.OfferSource=snapshot;
            return match;
        });
        if(offer==null){
            service.SetPreparationState(state);
            offer=await Task.Run(()=>service.BeginDeferred(state,selected,true,preset,exportAllPresets:true,compareBeforePack:true,modsOnly:true));
        }else await Task.Run(()=>service.UpgradeInvitation(offer));
        output.Text=T("Preparando rota P2P…","Preparing P2P route…");
        await Task.Run(()=>service.Engine.PrepareInviteRoute());
        string code=service.OpenInvitation(offer);
        if(code==null){output.Clear();return;}
        sendLabel.Text+= " · "+P2PService.DiagnosticId(offer.Id);
        output.Text=code;status.Text="";
    }
    async Task Connect(){
        var invite=P2PInvite.Decode(input.Text.Trim());
        if(invite.Mode!="installed-zip")throw new IOException(T("Este link usa o formato antigo. Peça um novo link ao amigo.","This link uses the old format. Ask your friend for a new link."));
        string code=input.Text.Trim();
        if(invite.Kind=="offer"){
            if(!Directory.Exists(destination.Text))ChooseFolder();
            if(!Directory.Exists(destination.Text))throw new IOException(T("Escolha a pasta de instalação.","Choose the installation folder."));
            string target=CheckedDestination(destination.Text,invite);
            string prompt=invite.Schema==3?T("Sincronizar os mods do pacote ","Sync mods from the pack "):T("Receber e instalar o pacote ","Receive and install pack ");
            P2PReceiveOptions legacyOptions=null;
            if(invite.Schema==3){
                var consent=T("Se o jogo estiver limpo, o Mod Loader vai baixar e instalar os mods automaticamente. Mantenha o jogo fechado.",
                    "If the game is clean, Mod Loader will download and install the mods automatically. Keep the game closed.");
                if(GeneralDialog.Message(this,prompt+invite.Name+".\n\n"+consent,T("Conectar ao anfitrião","Connect to the host"),MessageBoxButtons.OKCancel)!=DialogResult.OK)return;
            }else{
                legacyOptions=ChooseReceiveOptions(invite.Name,false,new string[0],true);
                if(legacyOptions==null)return;
            }
            service.ArmConnectionDiagnostic(invite.Folder,false);
            P2PSession session;
            try{
                if(!service.Engine.Running)await Task.Run(()=>service.Start(Report));
                session=await Task.Run(()=>{
                    var accepted=service.Accept(code,target,true,legacyOptions,autoSyncOnClean:invite.Schema==3);
                    if(!accepted.Completed&&(accepted.Held||accepted.Error!=null||!accepted.AutoInstall||
                        !String.Equals(accepted.Destination,target,StringComparison.OrdinalIgnoreCase)))service.RetryInstalled(accepted,target);
                    return accepted;
                });
            }catch(Exception ex){
                service.ConnectionDiagnosticPhase(invite.Folder,"local_failure",ex);
                throw;
            }
            if(session.Completed){
                input.Clear();
                status.ForeColor=GeneralStyle.Foreground;
                status.Text=T("Este convite já foi concluído. Peça um novo convite para sincronizar novamente.",
                    "This invitation was already completed. Ask for a new invitation to sync again.");
                return;
            }
        }else{
            if(!service.Engine.Running)await Task.Run(()=>service.Start(Report));
            await Task.Run(()=>service.Authorize(code));
        }
        input.Clear();
        status.ForeColor=GeneralStyle.Foreground;
        status.Text=invite.Kind=="accept"?T("Resposta confirmada. Conectando ao amigo…","Reply confirmed. Connecting to your friend…"):"";
    }
    async void ChooseIncoming(P2PSession session,bool full){
        try{await service.ChooseIncoming(session,full,comparison=>{
            if(IsDisposed||!IsHandleCreated)return null;
            return (int[])Invoke((Func<int[]>)(()=>ReviewSyncExtras(comparison)));
        });}
        catch(Exception ex){if(!IsDisposed)Failed(ex);}
        if(!IsDisposed)await Poll();
    }
    int[] ReviewSyncExtras(P2PSyncComparison comparison){
        if(IsDisposed||comparison.Session.Discarded)return null;
        string summary=comparison.ProjectName??comparison.Session.Name;
        if(comparison.ModsOnly&&!String.IsNullOrWhiteSpace(comparison.PresetName))
            summary+="\r\n"+String.Format(T("Preset instalado nesta transferência · {0}\r\nOs demais presets ficam disponíveis no projeto.",
                "Preset installed in this transfer · {0}\r\nThe other presets remain available in the project."),comparison.PresetName);
        if(comparison.NightCoop)summary+="\r\n"+T("Os arquivos do pacote serão conferidos. Você pode guardar extras do NightCoop em backup.","Pack files will be verified. You can back up NightCoop extras.");
        if(comparison.Different!=null){
            summary+=String.Format(T("\r\n{0} mods a instalar · {1} diferentes · {2} iguais","\r\n{0} mods to install · {1} different · {2} matching"),
                comparison.Missing.Length,comparison.Different.Length,comparison.Matching);
        }
        if(comparison.Unverified>0)
            summary+="\r\n"+String.Format(T("Fora do envio por falha ou dependência: {0}","Skipped due to a failure or dependency: {0}"),comparison.Unverified);
        if(comparison.GeneratedConfigs!=null&&comparison.GeneratedConfigs.Length>0){
            summary+=String.Format(T("\r\nConfigurações do anfitrião ({0})","\r\nHost settings ({0})"),comparison.GeneratedConfigs.Length)
                +"\r\n"+String.Join("\r\n",comparison.GeneratedConfigs);
        }
        var options=ChooseReceiveOptions(summary,comparison.Exact,comparison.UserFolders,false,comparison.ModsOnly);
        if(options==null)return null;
        comparison.ReceiveOptions=options;
        if(comparison.Extras.Length==0&&comparison.HostOutsideDifferences.Length==0)return new int[0];
        using(var dialog=new GeneralSyncReviewDialog(comparison)){
            var answer=dialog.ShowDialog(this);
            return answer==DialogResult.Yes?dialog.SelectedExtras:answer==DialogResult.No?new int[0]:null;
        }
    }

    P2PReceiveOptions ChooseReceiveOptions(string name,bool exact,string[] folders,bool legacy,bool modsOnly=false){
        using(var dialog=new GeneralDialog(T("Confirmar sincronização","Confirm sync")){RequiresDecision=true,ClientSize=new Size(680,410)}){
            var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,Padding=new Padding(22,8,22,18)};
            var intro=GeneralMessageText.Create(name+"\r\n\r\n"+(modsOnly
                ?T("Os mods que faltam serão instalados. Os arquivos conflitantes serão substituídos pelos do anfitrião.",
                   "Missing mods will be installed. Conflicting files will be replaced with the host’s copies.")
                :exact
                ?T("O receptor vai usar as versões do anfitrião, inclusive as mais antigas. Se algum mod divergir ao final, a sincronização ficará incompleta.",
                   "The receiver will use the host's versions, including older ones. Any remaining mismatch leaves the sync incomplete.")
                :T("Escolha como instalar este pacote.","Choose how to install this pack."))+
                (legacy?T("\r\nEste convite antigo só autoriza a pasta do jogo.","\r\nThis older invitation only authorizes the game folder."):""),new[]{name});
            layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            layout.Controls.Add(new GeneralScrollView(intro),0,0);
            var update=new CheckBox{AutoSize=true,Checked=true,Text=modsOnly?T("Usar as versões do anfitrião nos mods reconhecidos","Use the host’s versions for recognized mods"):T("Atualizar mods com versão anterior reconhecida","Update mods with a recognized older version")};
            var backup=new CheckBox{Name="P2PBackupReplacements",AutoSize=true,Checked=false,
                Text=T("Deseja fazer backup dos arquivos que serão substituídos?",
                    "Back up the files that will be replaced?")};
            var replace=new CheckBox{AutoSize=true,Text=T("Substituir arquivos com conflito pelos do anfitrião","Replace conflicting files with the host’s copies")};
            EventHandler toggleBackup=(s,e)=>{
                backup.Enabled=update.Checked||replace.Checked;
                if(!backup.Enabled)backup.Checked=false;
            };
            update.CheckedChanged+=toggleBackup;
            replace.CheckedChanged+=toggleBackup;
            var controls=exact||modsOnly?new[]{backup}:new[]{update,backup,replace};
            foreach(var control in controls){
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(control,0,layout.RowStyles.Count-1);
            }
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(new Label{AutoSize=true,Text=T("O novo backup P2P substitui o anterior deste destino após a instalação.",
                "After installation, this backup replaces the previous P2P backup for this destination.")},0,layout.RowStyles.Count-1);
            var personal=new CheckBox{AutoSize=true,Text=T("Permitir instalação nas pastas abaixo","Allow installation in the folders below")};
            if(folders.Length>0){
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(personal,0,layout.RowStyles.Count-1);
                var paths=GeneralMessageText.Create(String.Join("\r\n",folders),new string[0]);
                layout.RowStyles.Add(new RowStyle(SizeType.Percent,70));
                layout.Controls.Add(new GeneralScrollView(paths),0,layout.RowStyles.Count-1);
            }
            var commands=GeneralTableDialogLayout.Commands();
            var start=GeneralStyle.Button(T("Continuar","Continue"),()=>dialog.Complete(DialogResult.OK),true);
            if(exact&&folders.Length>0){
                start.Enabled=false;
                personal.CheckedChanged+=(s,e)=>start.Enabled=personal.Checked;
            }
            var cancel=GeneralStyle.Button(T("Cancelar","Cancel"),()=>dialog.Complete(DialogResult.Cancel));
            commands.Controls.Add(start);commands.Controls.Add(cancel);
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));layout.Controls.Add(commands,0,layout.RowStyles.Count-1);
            dialog.Content.Controls.Add(layout);dialog.CancelButton=cancel;
            GeneralStyle.Apply(dialog,GeneralStyle.Dark);
            if(dialog.ShowDialog(this)!=DialogResult.OK)return null;
            return new P2PReceiveOptions{Exact=exact,UseHostVersions=modsOnly,UpdateKnown=update.Checked,BackupUpdates=backup.Checked,ReplaceConflicts=replace.Checked,
                UserFolders=personal.Checked?folders:new string[0]};
        }
    }

    async void ShowSyncDifferences(P2PSession session) {
        try {
            if(GeneralDialog.FocusOpen<GeneralSyncDifferencesDialog>(this,session.Id))return;
            var differences = await Task.Run(() => service.ReadSyncDifferences(session));
            if (IsDisposed || !Visible || session.HistoryDismissed||GeneralDialog.FocusOpen<GeneralSyncDifferencesDialog>(this,session.Id)) return;
            using (var dialog = new GeneralSyncDifferencesDialog(differences,openLocation:path=>OpenDifferenceLocation(session.Destination,path)))
                await dialog.ShowModelessAsync(this,session.Id);
        } catch (Exception ex) { if (!IsDisposed) Failed(ex); }
    }
    void OpenDifferenceLocation(string destination,string relative){
        try{
            if(String.IsNullOrWhiteSpace(destination)||GeneralInstallRoutes.External(relative))return;
            string path=Safe.In(destination,relative);
            if(File.Exists(path))System.Diagnostics.Process.Start("explorer.exe","/select,\""+path+"\"");
            else if(Directory.Exists(path))System.Diagnostics.Process.Start("explorer.exe","\""+path+"\"");
            else throw new IOException(T("O arquivo já não está na pasta do jogo.","The file is no longer in the game folder."));
        }catch(Exception ex){Failed(ex);}
    }
    void RestoreTransferBackup(P2PSession session){Run(async()=>{
        var installer=new InstalledSnapshotInstaller(session.Destination,service.ApplicationData,catalog);
        if(await GeneralP2PBackupDialog.Restore(this,installer,session.ReceiptId)){
            service.MarkSyncBackupRestored(session.ReceiptId);
            status.Text=T("Backup P2P restaurado.","P2P backup restored.");
        }
    });}
    void Retry(P2PSession session){Run(async()=>{
        P2PReceiveOptions reviewed=null;
        if(!session.Sender&&session.ReceiveOptions!=null&&session.ReceiveOptions.NeedsReview){
            reviewed=ChooseReceiveOptions(session.Name,false,new string[0],false,true);
            if(reviewed==null)return;
        }
        if(!service.Engine.Running)await Task.Run(()=>service.Start(Report));
        await Task.Run(()=>{if(session.Sender)service.RetryPreparation(session);else service.RetryInstalled(session,session.Destination,reviewed);});
    });}
    void CloseTransfer(P2PSession session){
        if(!session.Completed&&!session.Sender){Discard(session);return;}
        Run(()=>Task.Run(()=>{
            if(session.Completed)service.DismissCompletedTransfer(session);
            else service.CancelSend(session);
        }));
    }
    void Discard(P2PSession session){Run(async()=>{
        if(GeneralDialog.Message(this,T("Descartar o download? Instalações interrompidas serão revertidas. Arquivos já instalados serão mantidos.","Discard the download? Interrupted installations will roll back. Files already installed will be kept."),T("Descartar recebimento","Discard download"),MessageBoxButtons.YesNo)==DialogResult.Yes)
            await Task.Run(()=>service.DiscardIncoming(session));
    });}
    void Import(P2PSession session){
        try{
            if(service.RegisterProject!=null){Run(()=>Task.Run(()=>service.PublishProject(session,true)));return;}
            var manifest=service.InstalledManifest(session);
            ReceivedList=manifest.Project??manifest.List;
            InstalledReceiptId=session.ReceiptId;InstalledDestination=session.Destination;
            Complete(DialogResult.OK);
        }catch(Exception ex){Failed(ex);}
    }
    internal string[] ModpackSelection(bool all,out string preset){
        preset=all?null:ExportPreset;
        return all?state.List.Mods.Select(item=>item.Id).ToArray():ExportIds;
    }
    async Task GenerateModpack(){
        bool all=ExportPreset==null;
        if(!all){
            var scope=GeneralDialog.Message(this,T("Quais presets incluir no ZIP?","Which presets should the ZIP include?")+"\r\n"+
                T("Preset selecionado: ","Selected preset: ")+presets.Text,T("Gerar modpack","Generate modpack"),
                MessageBoxButtons.YesNoCancel,MessageBoxIcon.Question,MessageBoxDefaultButton.Button1,
                yesLabel:T("Só este preset","This preset only"),noLabel:T("Todos os presets","All presets"),signal:false);
            if(scope!=DialogResult.Yes&&scope!=DialogResult.No)return;
            all=scope==DialogResult.No;
        }
        string preset;
        var selected=ModpackSelection(all,out preset);
        if(selected.Length==0)throw new IOException(T("Este preset não contém mods.","This preset has no mods."));
        status.ForeColor=GeneralStyle.Foreground;
        status.Text=T("Conferindo os mods antes de gerar o modpack…","Verifying mods before creating the modpack…");
        var manifest=await Task.Run(()=>InstalledSnapshot.Inspect(P2PService.ExportState(state,preset,selected,preset==null),selected,catalog,service.ApplicationData,true,true));
        using(var save=new SaveFileDialog{Title=T("Salvar modpack","Save modpack"),Filter="Modpack ZIP|*.zip",FileName="Modpack.zip",OverwritePrompt=false}){
            if(save.ShowDialog(this)!=DialogResult.OK){status.Text="";return;}
            if(File.Exists(save.FileName))throw new IOException(T("Escolha um nome que ainda não exista.","Choose a name that does not already exist."));
            string path=save.FileName;
            await Task.Run(()=>InstalledSnapshot.CreateModpack(path,manifest,state.Destination,catalog,Report));
            status.Text=T("ZIP pronto. Extraia o conteúdo na pasta raiz do jogo de destino.","ZIP ready. Extract its contents into the destination game's root folder.");
        }
    }
    void AskToReviewVerification(){
        if(reviewingVerification||IsDisposed||!Visible)return;
        var issue=service.SnapshotSessions().Where(session=>!session.Discarded).Select(session=>session.VerificationIssue)
            .FirstOrDefault(pending=>pending!=null&&!pending.Decision.Task.IsCompleted);
        if(issue==null)return;
        reviewingVerification=true;
        try{
            var summary=String.Format(T("{0} mods verificados. {1} falharam na conferência.",
                "{0} mods verified. {1} failed verification."),issue.Included,issue.Failures.Length);
            var details=String.Join("\r\n\r\n",issue.Failures.Select(failure=>failure.Name+"\r\n"+failure.Message));
            var answer=GeneralDialog.Message(this,summary+"\r\n"+T("Os mods abaixo e os que dependem deles ficarão fora.",
                "The mods below and their dependents will be left out.")+"\r\n\r\n"+details,
                T("Conferência dos mods","Mod verification"),issue.Included==0?MessageBoxButtons.OK:MessageBoxButtons.YesNo,MessageBoxIcon.Warning,
                issue.Included==0?MessageBoxDefaultButton.Button1:MessageBoxDefaultButton.Button2,yesLabel:T("Enviar verificados","Send verified mods"),
                noLabel:T("Cancelar envio","Cancel transfer"),signal:false,modNames:issue.Failures.Select(failure=>failure.Name));
            issue.Decision.TrySetResult(answer==DialogResult.Yes);
        }finally{reviewingVerification=false;}
    }
    async Task Poll(){
        if(busy||polling||IsDisposed||ReceivedList!=null)return;
        polling=true;
        try{
            var sessions=service.SnapshotSessions().Where(s=>!s.Discarded&&!s.HistoryDismissed&&s.Mode=="installed-zip"&&
                (s.Peer!=null||s.Recipients.Length!=0)).ToArray();
            var views=await Task.Run(()=>{
                var result=new Dictionary<P2PSession,P2PTransferStatus>();
                if(!service.Engine.Running){foreach(var session in sessions)result.Add(session,new P2PTransferStatus{Unavailable=true});return result;}
                HashSet<string> peers;
                try{peers=sessions.Length==0?new HashSet<string>():service.ConnectedPeers();}
                catch(System.Net.WebException){foreach(var session in sessions)result.Add(session,new P2PTransferStatus{Unavailable=true});return result;}
                foreach(var session in sessions){
                    try{result.Add(session,service.TransferStatus(session,peers));}
                    catch(System.Net.WebException){result.Add(session,new P2PTransferStatus{Unavailable=true});}
                }
                return result;
            });
            if(IsDisposed)return;
            RefreshCards(views);
            string unmatched=service.UnmatchedInvitationId;
            if(status.Text.Length==0||status.Text==mismatchMessage){
                mismatchMessage=unmatched!=null&&service.InvitationOpen(offer)
                    ?T("Pedido para outro convite (","Request for another invitation (")+unmatched+
                        T("). Copie e envie o link atual acima.","). Copy and send the current link above.")
                    :"";
                if(status.Text!=mismatchMessage){
                    status.ForeColor=GeneralStyle.Danger;status.Text=mismatchMessage;
                    tips.SetToolTip(status,mismatchMessage);
                }
            }
            UpdateActions();
        }catch(Exception ex){if(!IsDisposed)Failed(ex);}
        finally{polling=false;}
        AskToReviewVerification();
        if(!IsDisposed&&autoStart&&offer!=null&&(offer.Completed||offer.Discarded||offer.CompareBeforePack&&offer.Recipients.Length>0)&&!busy){
            offer=null;Run(PrepareLink);
        }
    }

    sealed class TransferCard {
        readonly GeneralP2PDialog owner;
        readonly P2PSession session;
        internal readonly GeneralSurface Frame=new GeneralSurface{Name="p2p-card"};
        readonly TableLayoutPanel layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,Margin=Padding.Empty};
        readonly TableLayoutPanel progressRow=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=Padding.Empty};
        readonly GeneralProgress progress=new GeneralProgress{Dock=DockStyle.Fill,Margin=Padding.Empty,Name="p2p-progress"};
        bool wasPreparing,packIndexed;
        int lastDownloadPercent;
        readonly LinkLabel detail=new LinkLabel{
            Dock=DockStyle.Fill,AutoEllipsis=true,Margin=Padding.Empty,UseMnemonic=false,Name="p2p-transfer-status",
            UseCompatibleTextRendering=false,LinkArea=new LinkArea(0,0)
        };
        readonly FlowLayoutPanel actions=new FlowLayoutPanel{Dock=DockStyle.Fill,Margin=Padding.Empty,WrapContents=false};
        readonly Button pause,retry,import,reply,dismiss,update,full,diagnostic,restore;
        readonly Control connection=new Control{Dock=DockStyle.Fill,Margin=Padding.Empty,Name="p2p-connection"};
        readonly Label dates=new Label{Dock=DockStyle.Fill,Margin=Padding.Empty,AutoEllipsis=true,Name="p2p-dates"};
        P2PTransferStatus last;
        bool connected;

        static string LocalTime(string stamp){
            DateTimeOffset value;
            return DateTimeOffset.TryParse(stamp,CultureInfo.InvariantCulture,
                DateTimeStyles.None,out value)
                ?value.ToLocalTime().ToString(T("dd/MM/yyyy HH:mm:ss","MMM d, yyyy HH:mm:ss"),
                    CultureInfo.GetCultureInfo(T("pt-BR","en-US"))):null;
        }
        DateTime? waitingSince;
        internal int Order,Height;

        internal TransferCard(GeneralP2PDialog owner,P2PSession session){
            this.owner=owner;this.session=session;
            detail.LinkColor=detail.VisitedLinkColor=GeneralStyle.Accent;
            detail.ActiveLinkColor=GeneralStyle.Foreground;
            detail.LinkClicked+=(s,e)=>{
                if(Equals(e.Link.LinkData,"skipped"))
                    GeneralDialog.Message(owner,String.Join(Environment.NewLine,session.SkippedModNames??new string[0]),
                        T("Mods ignorados nesta transferência","Mods skipped in this transfer"),MessageBoxButtons.OK);
                else owner.ShowSyncDifferences(session);
            };
            Frame.Padding=new Padding(16,12,16,12);Frame.AccessibleName=session.ToString();
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            foreach(int height in new[]{28,0,44,0,0})layout.RowStyles.Add(new RowStyle(SizeType.Absolute,height));
            layout.RowCount=5;Frame.Controls.Add(layout);
            var title=Heading(session.ToString());title.Font=GeneralStyle.Font(13,true);title.AutoEllipsis=true;title.UseMnemonic=false;
            title.TextAlign=ContentAlignment.MiddleLeft;
            var header=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=4,RowCount=1,Margin=Padding.Empty};
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,20));
            connection.Paint+=(s,e)=>{
                e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using(var brush=new SolidBrush(connected?Color.SeaGreen:GeneralStyle.DangerFill))
                    e.Graphics.FillEllipse(brush,2,(connection.Height-10)/2,10,10);
            };
            dates.TextAlign=ContentAlignment.MiddleLeft;
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            diagnostic=GeneralStyle.Button("",()=>owner.CopyDiagnostic(session));
            owner.IconButton(diagnostic,"copy",T("Copiar diagnóstico","Copy diagnostics"));
            diagnostic.Name="p2p-copy-diagnostic";diagnostic.Visible=false;
            dismiss=GeneralStyle.Button("",()=>owner.CloseTransfer(session));
            owner.IconButton(dismiss,"close",T("Cancelar transferência","Cancel transfer"));dismiss.Name="p2p-dismiss";
            header.Controls.Add(connection,0,0);header.Controls.Add(title,1,0);
            header.Controls.Add(diagnostic,2,0);header.Controls.Add(dismiss,3,0);
            layout.Controls.Add(header,0,0);layout.Controls.Add(dates,0,1);
            layout.Controls.Add(progressRow,0,2);
            layout.Controls.Add(detail,0,3);layout.Controls.Add(actions,0,4);
            progressRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            progressRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,0));
            progressRow.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            progress.BackColor=GeneralStyle.Surface;
            progressRow.Controls.Add(progress,0,0);
            pause=GeneralStyle.Button("",()=>owner.Run(()=>Task.Run(()=>owner.service.Pause(session))));
            owner.IconButton(pause,"pause",T("Pausar","Pause"));pause.Name="p2p-pause";progressRow.Controls.Add(pause,1,0);
            retry=GeneralStyle.Button(T("Retomar","Resume"),()=>owner.Retry(session));retry.Name="p2p-retry";
            restore=GeneralStyle.Button(T("Restaurar backup","Restore backup"),()=>owner.RestoreTransferBackup(session));restore.Name="p2p-restore-backup";
            import=GeneralStyle.Button(T("Importar lista","Import list"),()=>owner.Import(session));import.Name="p2p-import-list";
            reply=GeneralStyle.Button(T("Copiar resposta","Copy reply"),()=>{
                owner.Copy(owner.service.Invitation(session));
                owner.status.ForeColor=GeneralStyle.Foreground;
                owner.status.Text=T("Envie a resposta ao anfitrião. Ele deve colar em Link recebido do amigo e clicar em Conectar.","Send the reply to the host. They paste it in Link received from your friend and click Connect.");
                owner.UpdateActions();
            });reply.Name="p2p-reply";
            update=GeneralStyle.Button(T("Atualizar mods","Update mods"),()=>owner.ChooseIncoming(session,false),true);
            update.Name="p2p-update";
            full=GeneralStyle.Button(T("Pacote completo","Full pack"),()=>owner.ChooseIncoming(session,true));
            full.Name="p2p-full";
            actions.Controls.AddRange(new Control[]{update,full,retry,import,reply,restore});
        }
        void SetHint(Control control,string message){
            if(owner.tips.GetToolTip(control)!=message)owner.tips.SetToolTip(control,message);
        }
        P2PRecipientProgress InstallingRecipient(P2PRecipientProgress[] entries){
            if(!session.Sender)return null;
            var recipients=session.Recipients;
            for(int i=0;i<entries.Length&&i<recipients.Length;i++){
                if(recipients[i].Phase=="installing")return entries[i];
            }
            return null;
        }

        P2PRecipientProgress HostPreparation(P2PSyncProgress scan,bool awaiting,bool waitingForHost,P2PTransferStatus view){
            string label=session.Sender?T("Anfitrião (você)","Host (you)"):T("Anfitrião","Host");
            if(scan!=null){
                bool measured=scan.Total>0;
                string stage=scan.Packing?T("Montando pacote","Building pack"):T("Conferindo mods","Checking mods");
                if(measured&&!scan.Packing)stage+=" · "+scan.Done+"/"+scan.Total;
                return new P2PRecipientProgress{Caption=label+" · "+stage,
                    Percent=measured?scan.Done*100/scan.Total:0,Indeterminate=!measured};
            }
            long total=System.Threading.Interlocked.Read(ref session.PreparationTotal);
            long bytes=System.Threading.Interlocked.Read(ref session.PreparationBytes);
            bool waitingWithConnection=waitingForHost&&view.Connected&&view.HostDecision!=P2PService.HostPreparationFailed&&
                view.HostDecision!=P2PService.HostSourceUnavailable&&view.HostDecision!=P2PService.HostPreparationPaused;
            return new P2PRecipientProgress{
                Caption=label+" · "+(awaiting?T("Conferindo mods","Checking mods"):T("Montando pacote","Building pack")),
                Indeterminate=waitingWithConnection||(session.Sender&&session.Stage!=null&&total==0),
                Percent=total>0?(int)Math.Min(100,bytes*100.0/total):0
            };
        }

        static string IncomingPreparation(P2PSession session,P2PTransferStatus view){
            if(!session.CompareBeforePack||session.Sender)return "";
            // The last host decision remains meaningful if the transport drops afterwards.
            switch(view.HostDecision){
                case P2PService.HostDeclined:return T("O anfitrião recusou o convite.","The host declined the invitation.");
                case P2PService.HostPreparationFailed:return T("Falha no preparo. O anfitrião pode tentar novamente.","Preparation failed. The host can retry.");
                case P2PService.HostSourceUnavailable:return T("O anfitrião precisa abrir o projeto de origem.","The host needs to open the source project.");
                case P2PService.HostPreparationPaused:return T("Preparo pausado pelo anfitrião.","Preparation paused by the host.");
            }
            if(view.Unavailable)return T("Serviço P2P indisponível. A escolha foi preservada.","P2P service unavailable. Your choice was saved.");
            if(!view.Connected)return T("Conexão perdida. A escolha foi preservada.","Connection lost. Your choice was saved.");
            switch(view.HostDecision){
                case P2PService.HostPreparing:return T("O anfitrião está preparando o pacote…","The host is preparing the pack…");
                case P2PService.HostWaitingForTransfer:return T("Escolha recebida. Aguardando o canal de transferência…","Choice received. Waiting for the transfer channel…");
                default:return T("Escolha enviada. Aguardando confirmação do anfitrião…","Choice sent. Waiting for the host to confirm…");
            }
        }
        internal void Refresh(P2PTransferStatus view){
            if(view!=null&&(last==null||!session.Paused))last=view;
            var connectionView=view??last??new P2PTransferStatus();
            if(connected!=connectionView.Connected){connected=connectionView.Connected;connection.Invalidate();}
            string connectionHint=connected?T("Conectado · conexão P2P ativa","Connected · P2P connection is active"):
                connectionView.Unavailable?T("Desconectado · serviço P2P indisponível","Disconnected · P2P service unavailable"):
                T("Desconectado · sem conexão P2P ativa","Disconnected · no active P2P connection");
            string started=LocalTime(session.CreatedUtc),first=LocalTime(session.ConnectedUtc),ended=LocalTime(session.DisconnectedUtc);
            dates.Text=first!=null?T("Primeira conexão: ","First connected: ")+first:
                started!=null?T("Sessão criada: ","Session created: ")+started:"";
            dates.ForeColor=GeneralStyle.Muted;
            var history=new[]{started==null?null:T("Sessão criada: ","Session created: ")+started,
                first==null?null:T("Primeira conexão: ","First connected: ")+first,
                ended==null?null:T("Última desconexão: ","Last disconnected: ")+ended}.Where(value=>value!=null);
            string historyHint=String.Join("\n",history);
            connection.AccessibleName=connectionHint;
            SetHint(connection,historyHint.Length==0?connectionHint:connectionHint+"\n"+historyHint);
            SetHint(dates,historyHint);
            layout.RowStyles[1].Height=dates.Text.Length==0?0:22;
            view=last??new P2PTransferStatus();
            if(session.Sender||session.Completed||session.PayloadHash!=null||!session.Deferred)packIndexed=false;
            else if(session.Paused||view.Connected&&!view.Unavailable)packIndexed=session.Paused||view.PackIndexed;
            bool prepared=session.PayloadHash!=null||session.Completed||!session.Deferred||packIndexed;
            bool awaiting=session.CompareBeforePack&&!prepared&&!owner.service.HasSyncChoice(session);
            bool preview=awaiting&&owner.service.HasSyncPreview(session);
            string remoteChoice=session.Sender?session.Recipients.Select(peer=>peer.SyncChoicePhase).FirstOrDefault():null;
            bool waitingConnection=!session.Completed&&!session.Paused&&!view.RemotePaused&&session.Phase==null&&
                (!view.Connected||!view.Accepted&&!preview&&remoteChoice==null);
            if(waitingConnection&&!waitingSince.HasValue)waitingSince=DateTime.UtcNow;
            if(!waitingConnection)waitingSince=null;
            bool delayed=view.HostDecision==null&&waitingSince.HasValue&&(DateTime.UtcNow-waitingSince.Value).TotalSeconds>=30;
            diagnostic.Visible=(delayed||view.Unavailable||session.Error!=null)&&owner.service.GetConnectionDiagnostic(session.Id)!=null;
            var scan=session.SyncProgress;
            var issue=session.VerificationIssue;
            var hostScan=connectionView.HostScan;
            bool scanningHost=!session.Sender&&hostScan!=null&&connectionView.Connected&&!connectionView.Unavailable&&
                !session.Paused&&!view.RemotePaused&&!session.Held&&!session.RecoveryPending&&!prepared&&
                session.Error==null&&session.Phase==null&&(!awaiting||!preview);
            bool comparingLocal=!session.Sender&&!prepared&&session.Phase==null&&scan!=null&&session.SyncMode!=0;
            bool hostBlocked=!session.Sender&&session.CompareBeforePack&&!prepared&&
                (connectionView.HostDecision==P2PService.HostPreparationFailed||connectionView.HostDecision==P2PService.HostDeclined||
                 connectionView.HostDecision==P2PService.HostSourceUnavailable||connectionView.HostDecision==P2PService.HostPreparationPaused);
            bool comparingRemote=session.Sender&&session.Error==null&&awaiting&&remoteChoice=="comparing"&&connectionView.Connected&&!connectionView.Unavailable;
            bool scanning=scan!=null||scanningHost||session.Sender&&awaiting&&!preview&&session.Stage!=null;
            string hostPreparation=IncomingPreparation(session,connectionView);
            bool waitingForHost=!session.Sender&&session.CompareBeforePack&&!prepared&&session.Error==null&&view.Connected&&!view.Unavailable&&
                !session.Held&&!session.RecoveryPending&&!session.Paused&&!view.RemotePaused&&
                (!awaiting||session.SyncMode!=0||!preview&&(view.Accepted||view.HostDecision==P2PService.HostApproved));

            bool syncDifferences=session.SyncLocalExtrasKept>0||session.SyncHostFilesDifferent>0;
            int omitted=(session.SkippedModNames??new string[0]).Length;
            bool incomplete=session.ModsOnly&&(omitted>0||session.ReceiverSkippedCount>0);
            bool ready=!incomplete&&!session.Sender&&session.Completed&&session.ListImported&&session.ProjectError==null&&(session.ModsOnly||session.ModsOutsidePack==0)&&!syncDifferences&&!session.SyncBackupRestored;
            string installedMessage=session.ModsOnly?T("Mods conferidos. Projeto salvo.","Mods verified. Project saved."):InstalledMessage;
            if(session.ModsOnly&&session.ModsOutsidePack>0)
                installedMessage+=String.Format(T(" Itens só no catálogo: {0}."," Catalog-only items: {0}."),session.ModsOutsidePack);
            string differencesLink=T("Ver diferenças fora do pacote","View differences outside the pack");
            // A discarded receipt ends transport, but does not confirm delivery.
            int discarded=session.Sender&&session.Completed?session.Recipients.Count(peer=>peer.Phase=="discarded"):0;
            string message=session.Error??"";
            if(hostBlocked&&message.Length==0)message=hostPreparation;
            if(session.Held||session.RecoveryPending)message=T("Arquivo preservado. Clique em Retomar quando quiser continuar.","File preserved. Click Resume when you are ready.");
            else if(discarded>0)message=session.Recipients.Length==1
                ?T("Seu amigo descartou o recebimento.","Your friend discarded the download.")
                :String.Format(T("Instalações confirmadas: {0} · Recebimentos descartados: {1}","Confirmed installations: {0} · Discarded downloads: {1}"),
                    session.Recipients.Count(peer=>peer.Phase=="installed"),discarded);
            else if(session.SyncBackupRestored&&message.Length==0)message=T("Arquivos anteriores restaurados.","Previous files restored.");
            else if(session.Completed&&message.Length==0)message=session.Sender?T("Envio concluído","Send complete")
                :session.ProjectError??(ready?installedMessage
                    :session.ListImported&&syncDifferences?T("Projeto salvo · ","Project saved · ")+differencesLink
                    :session.ListImported&&session.ModsOutsidePack>0?T("Projeto salvo. Mods fora do pacote: ","Project saved. Mods outside the pack: ")+session.ModsOutsidePack
                    :session.ListImported?T("Instalação concluída. Projeto salvo.","Installation complete. Project saved."):T("Instalação concluída","Installation complete"));
            else if(message.Length==0&&session.NexusReviewing)message=T("Conferindo a lista no Nexus…","Checking the list on Nexus…");
            else if(message.Length==0&&session.Phase!=null)message=P2PService.PhaseLabel(session.Phase);
            else if(message.Length==0&&session.Paused)message=T("Pausado por você","Paused by you");
            else if(message.Length==0&&issue!=null)
                message=T("Aguardando revisão dos mods…","Waiting for mod review…");
            else if(message.Length==0&&scanning&&scan!=null&&scan.Item!=null)message=scan.Item;
            else if(message.Length==0&&scanningHost)message=hostScan.Packing?T("Compactando os arquivos para envio…","Compressing files for upload…"):
                T("O anfitrião está verificando os mods…","The host is checking the mods…");
            else if(message.Length==0&&waitingConnection&&(awaiting||prepared||session.Sender||!session.CompareBeforePack)){
                if(view.Unavailable)message=T("Sem resposta do serviço P2P local. Reabra o Mod Loader se persistir.","Local P2P service unavailable. Reopen Mod Loader if this persists.");
                else if(!view.Connected&&first!=null)message=T("Conexão perdida. Tentando reconectar…","Connection lost. Reconnecting…");
                else if(view.HostDecision==P2PService.HostWaiting)message=T("Pedido recebido. Aguardando a decisão do anfitrião…",
                    "Request received. Waiting for the host to decide…");
                else if(view.HostDecision==P2PService.HostApproved)message=T("Convite aceito. Finalizando a conexão…",
                    "Invitation accepted. Finishing the connection…");
                else if(!session.Sender&&view.Connected)message=T("Conectado ao anfitrião. Aguardando resposta ao convite…",
                    "Connected to the host. Waiting for a reply to the invitation…");
                else if(delayed)message=T("A conexão está demorando. Ainda tentando…","Connection is taking longer. Still trying…");
                else message=session.Sender?T("Convite aceito. Conectando ao amigo…","Invitation accepted. Connecting to your friend…")
                    :T("Conectando ao anfitrião…","Connecting to the host…");
            }
            else if(message.Length==0&&awaiting){
                if(session.Sender){
                    if(remoteChoice=="choice_sent")message=T("Seu amigo confirmou. Recebendo a seleção…","Your friend confirmed. Receiving the selection…");
                    else if(remoteChoice=="choice_failed")message=T("A escolha falhou no PC do seu amigo. Aguardando nova tentativa.","Your friend's choice failed. Waiting for them to retry.");
                    else if(remoteChoice=="comparing")message=T("Conferindo arquivos no PC do seu amigo…","Checking files on your friend's PC…");
                    else message=preview?T("Aguardando a escolha do amigo","Waiting for your friend's choice"):T("Conferindo mods do anfitrião","Checking the host's mods");
                }
                else if(view.RemotePaused)message=T("Pausado pelo amigo","Paused by friend");
                else if(session.AutoSyncOnClean||session.SyncMode!=0)message=preview
                    ?T("Conferindo os arquivos neste PC…","Checking files on this PC…")
                    :T("Aguardando a verificação do anfitrião","Waiting for the host to finish checking");
                else if(view.Accepted||preview)message=T("Conectado. Escolha as diferenças ou o pacote completo.","Connected. Choose differences or the full pack.");
                else message=T("Aguardando conexão com o anfitrião","Waiting to connect to the host");
            }
            else if(message.Length==0&&session.CompareBeforePack&&!prepared)message=session.Sender
                ?T("Escolha recebida. Preparando o pacote…","Choice received. Preparing the pack…")
                :hostPreparation;
            else if(message.Length==0&&!session.CompareBeforePack&&!prepared)message=T("Convite antigo. Gere um novo convite para escolher como receber.","Older invitation. Create a new invitation to choose how to receive.");
            else if(message.Length==0&&view.RemotePaused)message=T("Pausado pelo amigo","Paused by friend");
            else if(message.Length==0&&!view.Connected&&view.Recipients.Length==0)message=T("Aguardando conexão","Waiting for connection");
            string skippedLink=null;
            if(incomplete&&session.Completed&&discarded==0&&session.Error==null&&session.ProjectError==null&&!session.SyncBackupRestored){
                message=T("Sincronização parcial","Partial sync");
                if(omitted>0){
                    skippedLink=String.Format(T("Ver mods ignorados ({0})","View skipped mods ({0})"),omitted);
                    message+=" · "+skippedLink;
                }
                if(session.Sender&&session.ReceiverSkippedCount>0)
                    message+=String.Format(T(" · Ignorados no receptor ({0})"," · Skipped by receiver ({0})"),session.ReceiverSkippedCount);
                if(syncDifferences)message+=" · "+differencesLink;
            }
            var receivedConfigs=session.ReceivedGeneratedConfigs??new string[0];
            if(receivedConfigs.Length>0)message+=" · "+String.Format(T("{0} configurações geradas no pacote","{0} generated settings in the pack"),receivedConfigs.Length);
            if(detail.Text!=message){
                detail.Text=message;
                int linkStart=message.LastIndexOf(differencesLink,StringComparison.Ordinal);
                detail.Links.Clear();
                if(skippedLink!=null)detail.Links.Add(message.IndexOf(skippedLink,StringComparison.Ordinal),skippedLink.Length,"skipped");
                if(linkStart>=0)detail.Links.Add(linkStart,differencesLink.Length);
            }
            detail.ForeColor=session.Error!=null||session.ProjectError!=null||view.Unavailable?GeneralStyle.Danger
                :ready?(GeneralStyle.Dark?Color.PaleGreen:Color.DarkGreen):GeneralStyle.Foreground;
            SetHint(detail,receivedConfigs.Length==0?message:message+"\n"+String.Join("\n",receivedConfigs.Take(10)));
            var installing=!session.Sender&&session.Stage!=null&&session.Phase=="installing";
            var installProgress=session.InstallProgress;
            var entries=view.Recipients;
            if(installing){
                string phase=P2PService.InstallCaption(installProgress);
                int count=installProgress==null?0:installProgress.Total;
                entries=new[]{new P2PRecipientProgress{
                    Caption=T("Receptor (você)","Receiver (you)")+" · "+phase,
                    Percent=count>0?installProgress.Done*100/count:0,Finished=true,Indeterminate=count==0
                }};
                message=installProgress==null||installProgress.File==null?"":installProgress.File;
                detail.Text=message;owner.tips.SetToolTip(detail,message);
            }
            bool showTransfer=session.Sender?!awaiting:prepared||installing||session.Phase!=null||view.Percent>0;
            var comparison=comparingLocal?P2PService.ComparisonBar(scan,true):
                comparingRemote?entries.FirstOrDefault()??P2PService.ComparisonBar(null,false):null;
            bool showPreparation=!prepared&&(session.Sender?(!awaiting||scanning):
                !showTransfer&&(scanningHost||waitingForHost&&!comparingLocal));
            bool showingHost=showPreparation&&!comparingLocal&&(comparison==null||comparison.Indeterminate);
            bool justPrepared=prepared&&!packIndexed&&wasPreparing&&!session.Completed;
            wasPreparing=showingHost;
            if(session.Sender||!prepared||session.Completed||session.Phase!=null)lastDownloadPercent=0;
            else if(view.Connected&&!view.Unavailable&&!session.Paused)lastDownloadPercent=view.Percent;
            bool showLast=lastDownloadPercent>0&&(!view.Connected||view.Unavailable);

            if(entries.Length==0)entries=new[]{new P2PRecipientProgress{
                Caption=session.Sender?T("Envio do pacote","Pack upload"):
                    showLast?T("Último progresso recebido","Last download progress"):
                    session.Phase=="retry"?P2PService.PhaseLabel("retry"):T("Recebimento do pacote","Pack download"),
                Percent=session.Completed||session.Phase!=null?100:showLast?lastDownloadPercent:view.Percent,
                Finished=session.Completed||session.Phase!=null
            }};
            var activeTransfer=entries.FirstOrDefault(item=>!item.Finished);
            var shown=justPrepared?new P2PRecipientProgress{Caption=T("Pacote preparado","Pack prepared"),Percent=100,Finished=true}
                :showingHost?HostPreparation(session.Sender?scan:(scanningHost?hostScan:null),awaiting,waitingForHost,connectionView)
                :comparison??(showTransfer?activeTransfer??InstallingRecipient(entries)??entries[0]:null);

            bool showProgress=shown!=null&&session.Error==null&&!hostBlocked&&discarded==0;
            bool canPause=showProgress&&showTransfer&&activeTransfer!=null&&!session.Completed&&!session.Held&&
                !session.RecoveryPending&&(session.Sender||session.Stage==null);
            progressRow.Visible=showProgress;
            progressRow.ColumnStyles[1].Width=canPause?52:0;
            progressRow.SetColumnSpan(progress,canPause?1:2);
            pause.Visible=canPause;
            pause.Enabled=canPause&&!owner.busy&&owner.service.Engine.Running&&(!view.RemotePaused||session.Paused);
            ((GeneralButton)pause).IconKind=session.Paused?"play":"pause";
            pause.AccessibleName=session.Paused?T("Retomar","Resume"):view.RemotePaused?T("Pausado pelo amigo","Paused by friend"):T("Pausar","Pause");
            owner.tips.SetToolTip(pause,pause.AccessibleName);pause.Invalidate();
            progress.Indeterminate=showProgress&&shown.Indeterminate;
            if(showProgress){
                progress.Caption=shown.Caption;
                progress.Value=shown.Percent;
                SetHint(progress,entries.Length>1?String.Join("\n",entries.Select(item=>item.Caption+
                    (item.Indeterminate?"":" · "+item.Percent+"%"))):shown.Caption);
            }
            bool showRetry=!session.Completed&&!session.RecoveryPending&&(session.Held||session.Error!=null);
            bool showDiscard=!session.Sender&&!session.Completed&&session.Stage==null&&!session.RecoveryPending;
            bool showImport=!session.Sender&&session.Completed&&!session.ListImported&&session.ReceiptId!=null&&
                (owner.service.RegisterProject==null||session.ProjectError!=null);
            if(owner.service.RegisterProject!=null)import.Text=T("Salvar projeto","Save project");
            bool showReply=!session.Sender&&!session.Completed&&session.Phase==null&&!session.Automatic&&P2PInvite.DeviceValid(owner.service.Engine.Device);
            bool showChoices=!session.Sender&&awaiting&&!hostBlocked&&!session.AutoSyncOnClean&&session.SyncMode==0&&!session.Held&&!session.RecoveryPending&&session.Error==null;
            update.Visible=full.Visible=showChoices;
            retry.Visible=showRetry;import.Visible=showImport;reply.Visible=showReply;
            bool showRestore=!session.Sender&&session.Completed&&session.SyncBackupAvailable;
            restore.Visible=showRestore;
            foreach(Control action in actions.Controls)action.Enabled=!owner.busy;
            update.Enabled=full.Enabled=showChoices&&!owner.busy&&view.Connected&&!view.Unavailable&&!session.Paused&&!view.RemotePaused&&(view.Accepted||preview);
            if(update.Enabled)owner.service.NotifyChoice(session);
            dismiss.Visible=true;
            dismiss.Enabled=!owner.busy&&(session.Sender||session.Completed||showDiscard)&&
                !(session.AwaitingProjectSave&&owner.service.RegisterProject!=null);
            dismiss.AccessibleName=session.Completed?T("Remover transferência concluída","Remove completed transfer")
                :session.Sender?T("Cancelar envio","Cancel send"):T("Cancelar recebimento","Cancel download");
            owner.tips.SetToolTip(dismiss,dismiss.AccessibleName);
            int titleHeight=dismiss.MinimumSize.Height;
            layout.RowStyles[0].Height=titleHeight;
            int actionsHeight=showChoices||showRetry||showImport||showReply||showRestore?50:0;
            layout.RowStyles[2].Height=showProgress?44:0;
            layout.RowStyles[3].Height=message.Length==0?0:session.Error!=null||hostBlocked?64:28;
            layout.RowStyles[4].Height=actionsHeight;
            Height=Frame.Padding.Vertical+layout.RowStyles.Cast<RowStyle>().Sum(row=>(int)row.Height);
        }
    }
}


internal sealed partial class GeneralModWindow {
    P2PService p2p;
    Action releaseProjectSharing;
    void ReleaseProjectSharing(){
        if(releaseProjectSharing!=null)releaseProjectSharing();
        releaseProjectSharing=null;
        p2p=null;
    }
    GeneralProjectHome sharingHome;
    GeneralP2PDialog sharingDialog;

    internal void AttachSharingHome(GeneralProjectHome owner){
        sharingHome=owner;
        FormClosed+=(s,e)=>owner.DetachSharingWindow(this);
    }

    internal Control SharingPromptOwner {
        get{return sharingDialog!=null&&!sharingDialog.IsDisposed&&sharingDialog.Visible?(Control)sharingDialog:this;}
    }
    internal bool CanApplyReceivedProject {get{return !working&&!scanning&&projectDraft==null&&!DraftNameChanged&&(Enabled||sharingDialog!=null);}}
    internal void ReloadReceivedProject(GeneralProject received){
        if(project==null||project.Id!=received.Id)return;
        var saved=projectStore.Load(received);
        GeneralModLibrary.RestoreKnownMappings(saved.List,seed);
        state.List=saved.List;state.Destination=saved.Destination;state.SelectedPreset=saved.SelectedPreset;
        state.ReceivedPresetHashes=saved.ReceivedPresetHashes;
        state.BodyChoice=saved.BodyChoice;state.ReceivedPreset=saved.ReceivedPreset;state.ManualUpdateMods=saved.ManualUpdateMods;
        state.ChosenVariants=saved.ChosenVariants;state.ResolvedDownloads=saved.ResolvedDownloads;
        state.CyberpunkImports=saved.CyberpunkImports;state.SnapshotReceipts=saved.SnapshotReceipts;
        marked.Clear();statuses.Clear();statusDetails.Clear();progress.Clear();
        ResetColumnFilters();CapturePresetDraft();RebuildPresets();
        BeginInvoke((Action)(async()=>{if(!IsDisposed&&!working&&!scanning){ReadPresetPresentation();await Scan();if(!IsDisposed)AdoptReceivedPreset();}}));
    }

    void PrepareP2P(){
            if(p2p==null){
                if(sharingHome!=null)p2p=sharingHome.SharingService(data);
                else{
                    p2p=new P2PService(Path.Combine(data,"P2P"),P2PService.TransferStore,offerRecovery:true);
                    p2p.EnableInstalledReceive(catalog,data);
                    p2p.ConfirmConnection=session=>GeneralP2PDialog.AskConnection(this,()=>SharingPromptOwner,p2p,session);
                    p2p.ChooseVersion=difference=>GeneralVersionChoiceDialog.Ask(SharingPromptOwner,difference);
                    p2p.ChooseUpdates=count=>GeneralReceivedUpdateDialog.Ask(SharingPromptOwner,count);
                    p2p.ApproveUserFolders=folders=>GeneralP2PDialog.AskUserFolders(this,()=>SharingPromptOwner,folders);
                }
                p2p.SetPreparationState(CommittedProject());
                var service=p2p;
                Action<P2PSession> installed=session=>{
                    if(IsDisposed||!IsHandleCreated)return;
                    BeginInvoke((Action)(async()=>{
                        try{
                            if(p2p!=service)return;
                            if(sharingHome==null&&String.Equals(state.Destination,session.Destination,StringComparison.OrdinalIgnoreCase)){
                                var received=p2p.InstalledManifest(session);
                                GeneralProjectStore.BindReceivedVariants(state,received,session.ReceiptId,syncUpdatePreferences:received.ModsOnly||session.ReceiveOptions!=null&&session.ReceiveOptions.Exact);
                                Persist();if(!working&&!scanning)await Scan();
                            }

                        }catch(Exception ex){ShowError(ex);}
                    }));
                };
                service.SnapshotInstalled+=installed;
                releaseProjectSharing=()=>{
                    service.SnapshotInstalled-=installed;
                    if(sharingHome==null)try{service.Dispose();}catch(Exception){}
                };
            }
    }
    async Task ResumeP2P(){
        if(testMode||!File.Exists(Path.Combine(data,"P2P","sessions.json")))return;
        try{
            PrepareP2P();
            if(sharingHome==null)await GeneralProjectHome.RecoverSharing(this,p2p);
            if(!p2p.SnapshotSessions().Any(s=>!s.Completed&&(!s.Discarded||s.Sender)||Directory.Exists(p2p.Folder(s))))return;
            await Task.Run(()=>p2p.Start(_=>{}));
        }
        catch(Exception ex){OnlineDiagnostics.Failure("general.p2p.resume.failed",ex,"Retomar o compartilhamento P2P.");}
    }

    async void ShowP2P(){
        if(GeneralDialog.FocusOpen<GeneralP2PDialog>(this)||working||scanning||!ConfirmProjectNavigation())return;
        try{
            PrepareP2P();
            using(var dialog=new GeneralP2PDialog(p2p,state,catalog)){
                DialogResult result;
                sharingDialog=dialog;
                try{result=await dialog.ShowModelessAsync(this);}
                finally{sharingDialog=null;}
                if(IsDisposed||exitApproved||result!=DialogResult.OK||dialog.ReceivedList==null)return;
                if(working||scanning)throw new IOException(T("O recebimento foi preservado. Aguarde a operação atual e reabra o compartilhamento.",
                    "The transfer was preserved. Wait for the current operation and reopen sharing."));
                if(!await ReplaceList(dialog.ReceivedList,true,dialog.InstalledReceiptId,dialog.InstalledDestination))return;
                if(dialog.InstalledReceiptId!=null)p2p.MarkImported(dialog.InstalledReceiptId);
                if(dialog.InstallAfterReceive){foreach(var mod in state.List.Mods)marked.Add(mod.Id);DrawRows();StartSelected();}

            }
        }catch(Exception ex){ShowError(ex);}
    }
}
