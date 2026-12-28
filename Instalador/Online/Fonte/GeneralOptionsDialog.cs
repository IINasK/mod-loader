using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class GeneralOptionsDialog : GeneralDialog {
    readonly GeneralPicker theme = new GeneralPicker();
    readonly GeneralPicker language = new GeneralPicker();
    readonly TextBox folder = new TextBox(), destination=new TextBox();
    readonly bool projectOptions;
    readonly Label error = new Label();
    internal string ThemeValue { get; private set; }
    internal string LanguageValue { get; private set; }
    internal string DownloadFolder { get; private set; }
    internal string Destination { get; private set; }

    internal GeneralOptionsDialog(string theme, string language, string folder, Func<DownloadCache.CleanupPlan> previewCleanup = null,string installationFolder=null,Func<string,FixedInstaller.SaveBackupCleanup> previewSaveBackups=null,Func<GeneralOptionsDialog,Task> restoreP2P=null)
        : base(T("Opções", "Options")) {
        projectOptions=installationFolder!=null;
        bool showSaveCleanup=previewSaveBackups!=null&&!String.IsNullOrWhiteSpace(installationFolder)&&
            Directory.Exists(Path.Combine(installationFolder,".CoopModsOnline","backups"));
        ClientSize=new Size(660,projectOptions?530:430);
        Font=GeneralStyle.Font(12);
        AutoScaleMode=AutoScaleMode.Dpi;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=7,
            Padding=new Padding(24,12,24,20),Margin=Padding.Empty};
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        for(int row=0;row<7;row++)layout.RowStyles.Add(row==4?new RowStyle(SizeType.Percent,100):new RowStyle(SizeType.AutoSize));
        Content.Controls.Add(layout);
        layout.Controls.Add(SectionLabel(T("Aparência","Appearance"),0),0,0);
        var choices=new TableLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,ColumnCount=2,RowCount=2,Margin=Padding.Empty};
        choices.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));
        choices.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));
        choices.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        choices.RowStyles.Add(new RowStyle(SizeType.Absolute,44));
        choices.Controls.Add(FieldLabel(T("Tema","Theme")),0,0);
        var languageLabel=FieldLabel(T("Idioma","Language"));languageLabel.Margin=new Padding(10,0,0,6);
        choices.Controls.Add(languageLabel,1,0);
        Configure(this.theme,T("Tema","Theme"),new Padding(0,0,10,0));
        this.theme.Items.AddRange(new object[]{T("Claro — violeta","Light — violet"),T("Escuro","Dark"),
            T("Claro — vermelho","Light — red"),T("Preto e cinza","Black and gray")});
        this.theme.SelectedIndex=theme=="dark"?1:theme=="light-red"?2:theme=="black"?3:0;
        Configure(this.language,T("Idioma","Language"),new Padding(10,0,0,0));
        this.language.Items.AddRange(new object[]{"Português","English"});
        this.language.SelectedIndex=language=="en"?1:0;
        choices.Controls.Add(this.theme,0,1);choices.Controls.Add(this.language,1,1);layout.Controls.Add(choices,0,1);

        layout.Controls.Add(SectionLabel(T("Destinos","Locations"),16),0,2);
        var folders=new TableLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,ColumnCount=1,Margin=Padding.Empty};
        folders.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        this.folder.Text=folder??"";
        this.folder.ReadOnly=true;
        this.folder.AccessibleName=T("Pasta de downloads","Download folder");
        var downloads=FolderRow(this.folder.AccessibleName,this.folder,()=>Browse(this.folder,false));
        downloads.Margin=Padding.Empty;folders.Controls.Add(downloads);
        if(projectOptions){
            destination.Text=installationFolder;destination.Name="OptionsInstallationFolder";
            destination.AccessibleName=T("Pasta de instalação","Installation folder");
            var game=FolderRow(destination.AccessibleName,destination,()=>Browse(destination,true));
            game.Margin=new Padding(0,10,0,0);folders.Controls.Add(game);
        }
        layout.Controls.Add(folders,0,3);

        error.Dock=DockStyle.Fill;error.Margin=new Padding(0,6,0,0);
        error.AutoEllipsis=true;error.AccessibleName=T("Aviso","Notice");layout.Controls.Add(error,0,4);

        var maintenance=GeneralTableDialogLayout.Commands();
        maintenance.Name="OptionsMaintenance";
        if(previewCleanup!=null){
            var clean=GeneralStyle.Button(T("Limpar cópias antigas","Clear old copies"),()=>ClearOldCopies(previewCleanup));
            clean.Name="CleanOldCopies";maintenance.Controls.Add(clean);
        }
        if(showSaveCleanup){
            Button cleanSaves=null;
            cleanSaves=GeneralStyle.Button(T("Limpar backups de saves","Clear save backups"),
                async()=>await ClearSaveBackups(cleanSaves,()=>previewSaveBackups(installationFolder)));
            cleanSaves.Name="CleanOldSaveBackups";maintenance.Controls.Add(cleanSaves);
        }
        var report=GeneralStyle.Button(T("Reportar erro","Report a problem"),ShowSessionReport);
        report.Name="ReportSessionError";maintenance.Controls.Add(report);
        layout.Controls.Add(maintenance,0,5);
        if(restoreP2P!=null){
            var backups=GeneralTableDialogLayout.Commands();
            var restore=GeneralStyle.Button(T("Restaurar backup P2P","Restore P2P backup"),async()=>await restoreP2P(this));
            restore.Name="RestoreP2PBackup";
            backups.Controls.Add(restore);
            layout.Controls.Add(backups,0,6);
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));layout.RowCount=8;
            ClientSize=new Size(ClientSize.Width,ClientSize.Height+52);
        }

        var commands=GeneralTableDialogLayout.Commands();
        var save=GeneralStyle.Button(T("Salvar","Save"),Save,true);
        var cancel=GeneralStyle.Button(T("Cancelar","Cancel"),()=>Complete(DialogResult.Cancel));
        commands.Controls.Add(save);commands.Controls.Add(cancel);layout.Controls.Add(commands,0,restoreP2P==null?6:7);
        AcceptButton=save;CancelButton=cancel;
        GeneralStyle.Apply(this,GeneralStyle.Dark);
        this.folder.BorderStyle=destination.BorderStyle=BorderStyle.None;
        error.ForeColor=GeneralStyle.Danger;
    }

    static Label SectionLabel(string text,int top){
        return new Label{Text=text,AutoSize=true,Font=GeneralStyle.Font(13,true),Margin=new Padding(0,top,0,8)};
    }


    static string T(string pt, string en) { return GeneralStyle.T(pt, en); }

    async void ShowSessionReport() {
        if(GeneralDialog.FocusOpen<GeneralDialog>(this,"session-report"))return;
        using(var dialog=CreateSessionReport())await dialog.ShowModelessAsync(this,"session-report");
    }

    internal static GeneralDialog CreateSessionReport() {
        bool english = GeneralStyle.Language == "en";
        var dialog = new GeneralDialog(T("Reportar erro", "Report a problem")) { ClientSize = new Size(720, 520) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(24, 10, 24, 20) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var feedback = new Label { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8),
            Text = T("Copie o relatório e cole na conversa com quem vai te ajudar.", "Copy the report and paste it into your conversation with support.") };
        var preview = new TextBox { Name = "SessionReportPreview", Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
            AccessibleName = T("Relatório da sessão", "Session report"), Text = OnlineDiagnostics.Report(english) };
        var surface = new GeneralSurface { Dock = DockStyle.Fill, Padding = new Padding(12) };
        surface.Controls.Add(preview);
        var actions = GeneralTableDialogLayout.Commands();
        var copy = GeneralStyle.Button(T("Copiar relatório", "Copy report"), () => {
            try {
                Clipboard.SetText(preview.Text);
                feedback.Text = T("Relatório copiado.", "Report copied.");
            } catch (ExternalException) {
                feedback.Text = T("Não foi possível copiar. Tente novamente ou selecione o texto.", "Couldn't copy. Try again or select the text.");
            }
        }, true);
        copy.Name = "CopySessionReport";
        var close = GeneralStyle.Button(T("Fechar", "Close"), () => dialog.Close());
        actions.Controls.Add(copy);
        actions.Controls.Add(close);
        layout.Controls.Add(feedback, 0, 0);
        layout.Controls.Add(surface, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        dialog.Content.Controls.Add(layout);
        GeneralStyle.Apply(dialog, GeneralStyle.Dark);
        return dialog;
    }

    async Task ClearSaveBackups(Button button,Func<FixedInstaller.SaveBackupCleanup> preview){
        button.Enabled=false;
        ShowNotice(T("Conferindo os backups…","Checking backups…"));
        try{
            var plan=await Task.Run(preview);
            if(IsDisposed)return;
            if(plan.Count==0){ShowNotice(T("Nenhum backup antigo identificado.","No old backups identified."));return;}
            string summary=String.Format(T(
                "Excluir {0:N0} backups antigos de saves ({1})? A cópia mais recente, os saves originais e os backups dos mods serão preservados.",
                "Delete {0:N0} old save backups ({1})? The latest copy, original saves and mod backups will be kept."),
                plan.Count,GeneralStorageSize.Format(plan.Bytes));
            if(GeneralDialog.Message(this,summary,button.Text,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes){
                ShowNotice("");return;
            }
            var result=await Task.Run(()=>{
                int skipped;
                long bytes=plan.Apply(out skipped);
                return Tuple.Create(bytes,skipped);
            });
            if(IsDisposed)return;
            string notice=T("Espaço liberado: ","Space freed: ")+GeneralStorageSize.Format(result.Item1);
            if(result.Item2>0)notice+=" · "+String.Format(T("Backups não removidos: {0:N0}","Backups skipped: {0:N0}"),result.Item2);
            ShowNotice(notice);
        }catch(Exception ex){if(!IsDisposed)ShowNotice(ex.Message,true);}
        finally{if(!IsDisposed)button.Enabled=true;}
    }

    void ClearOldCopies(Func<DownloadCache.CleanupPlan> preview){
        try{
            var plan=preview();
            if(plan.Count==0){ShowNotice(T("Nenhuma cópia antiga encontrada.","No old copies found."));return;}
            string summary=String.Format(T(
                "Cópias antigas encontradas: {0:N0} ({1}). Reinstalar poderá exigir baixar novamente. Mods instalados, saves, arquivos em Downloads e transferências P2P serão preservados.",
                "Old copies found: {0:N0} ({1}). Reinstalling may require downloading again. Installed mods, saves, files in Downloads and P2P transfers will be preserved."),
                plan.Count,GeneralStorageSize.Format(plan.Bytes));
            if(GeneralDialog.Message(this,summary,T("Limpar cópias antigas","Clear old copies"),MessageBoxButtons.OKCancel)!=DialogResult.OK)return;
            int skipped;
            long bytes=plan.Apply(out skipped);
            string result=T("Espaço liberado: ","Space freed: ")+GeneralStorageSize.Format(bytes);
            if(skipped>0)result+=" · "+String.Format(T("Não removidos: {0:N0}","Skipped: {0:N0}"),skipped);
            ShowNotice(result);
        }catch(Exception ex){ShowNotice(ex.Message,true);}
    }

    void ShowNotice(string text,bool failed=false){
        if(failed)OnlineDiagnostics.Record("options.failed",null,"Falha ao aplicar uma opção.",new{Actual=text});
        error.ForeColor=failed?GeneralStyle.Danger:GeneralStyle.Foreground;
        error.Text=text;
    }

    static Label FieldLabel(string text) {
        return new Label { Text = text, AutoSize = true, Margin = new Padding(0, 0, 0, 6), UseMnemonic = false };
    }

    static void Configure(GeneralPicker picker, string label, Padding margin) {
        picker.Dock = DockStyle.Fill;
        picker.DropDownStyle = ComboBoxStyle.DropDownList;
        picker.Font = GeneralStyle.Font(12);
        picker.Margin = margin;
        picker.MinimumSize = new Size(120, 44);
        picker.AccessibleName = label;
    }

    internal static TableLayoutPanel FolderRow(string label,TextBox text,Action browseFolder){
        text.Dock=DockStyle.Fill;text.BorderStyle=BorderStyle.None;
        var row = new TableLayoutPanel {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 2,
            Margin = new Padding(0, 18, 0, 0)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        row.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        var folderLabel=FieldLabel(label);
        row.Controls.Add(folderLabel, 0, 0);
        row.SetColumnSpan(folderLabel, 2);
        var field=GeneralTableDialogLayout.Input(text);
        field.Margin=new Padding(0,0,10,0);
        row.Controls.Add(field,0,1);
        var browse = GeneralStyle.Button(T("Escolher pasta", "Choose folder"), browseFolder);
        browse.Margin = Padding.Empty;
        browse.Dock = DockStyle.Fill;
        browse.MinimumSize = new Size(140, 44);
        row.Controls.Add(browse, 1, 1);
        return row;
    }

    void Browse(TextBox field,bool install) {
        try {
            string selected=WindowsFolderPicker.Choose(this,
                install?T("Pasta de instalação","Installation folder"):T("Pasta de downloads","Download folder"),field.Text);
            if(selected==null)return;
            field.Text=install?WindowsFolderPicker.InstallationPath(selected):new OnlineDownloadWatch(selected).Folder;
            error.Text="";
        } catch(Exception ex) { ShowNotice(ex.Message,true); }
    }

    void Save() {
        try {
            string selectedFolder = new OnlineDownloadWatch(folder.Text).Folder;
            Destination=projectOptions?WindowsFolderPicker.InstallationPath(destination.Text):null;
            ThemeValue = theme.SelectedIndex == 1 ? "dark" : theme.SelectedIndex == 2 ? "light-red" : theme.SelectedIndex == 3 ? "black" : "light";
            LanguageValue = language.SelectedIndex == 1 ? "en" : "pt";
            DownloadFolder = selectedFolder;
            Complete(DialogResult.OK);
        } catch (Exception ex) { ShowNotice(ex.Message,true); }
    }
}

internal static class WindowsFolderPicker {
    const uint PickFolders=0x20, ForceFileSystem=0x40, PathMustExist=0x800;
    const uint FileSystemPath=0x80058000;
    const int Cancelled=unchecked((int)0x800704C7);

    internal static string InstallationPath(string input) {
        string path=(input??"").Trim();
        if(path.Length==0)return "";
        if(path.Length>=2&&path[0]=='"'&&path[path.Length-1]=='"')path=path.Substring(1,path.Length-2);
        path=path.Replace('/','\\');
        bool absoluteDrive=path.Length>=3&&Char.IsLetter(path[0])&&path[1]==':'&&path[2]=='\\';
        bool networkShare=path.StartsWith(@"\\",StringComparison.Ordinal)
            &&!path.StartsWith(@"\\?\",StringComparison.Ordinal)&&!path.StartsWith(@"\\.\",StringComparison.Ordinal);
        if((!absoluteDrive&&!networkShare)||!Directory.Exists(path))throw new IOException(GeneralStyle.T(
            "Informe o caminho completo de uma pasta existente.","Enter the full path of an existing folder."));
        path=Path.GetFullPath(path);
        Safe.NoLinks(path);
        return path;
    }

    internal static string Choose(IWin32Window owner,string title,string initial=null) {
        var dialog=(IFileDialog)new FileOpenDialog();
        IShellItem start=null,selected=null;
        try {
            uint options;
            dialog.GetOptions(out options);
            dialog.SetOptions(options|PickFolders|ForceFileSystem|PathMustExist);
            dialog.SetTitle(title);
            if(Directory.Exists(initial)){
                Guid type=typeof(IShellItem).GUID;
                if(SHCreateItemFromParsingName(initial,IntPtr.Zero,ref type,out start)>=0)
                    dialog.SetFolder(start);
            }
            int result=dialog.Show(owner.Handle);
            if(result==Cancelled)return null;
            Marshal.ThrowExceptionForHR(result);
            dialog.GetResult(out selected);
            string path;
            selected.GetDisplayName(FileSystemPath,out path);
            return path;
        } finally {
            if(selected!=null)Marshal.ReleaseComObject(selected);
            if(start!=null)Marshal.ReleaseComObject(start);
            Marshal.ReleaseComObject(dialog);
        }
    }

    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int SHCreateItemFromParsingName(string path,IntPtr bindContext,ref Guid type,out IShellItem item);

    [ComImport,Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    class FileOpenDialog {}

    [ComImport,Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileDialog {
        [PreserveSig] int Show(IntPtr owner);
        void SetFileTypes(uint count,IntPtr filters);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(IntPtr events,out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem folder);
        void SetFolder(IShellItem folder);
        void GetFolder(out IShellItem folder);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
    }

    [ComImport,Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem {
        void BindToHandler(IntPtr bindContext,ref Guid handler,ref Guid type,out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint format,[MarshalAs(UnmanagedType.LPWStr)] out string name);
    }
}
