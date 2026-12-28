using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

public sealed partial class InstalledSnapshotInstaller {
    string SyncBackupPath(string id){return Safe.In(records,"p2p-backups/"+id+".zip");}
    static IEnumerable<Change> SyncReplacements(Receipt receipt){
        return receipt.Files.Where(file=>file.Expected!=null&&file.Expected!=file.After);
    }

    void WriteSyncBackup(Receipt receipt,string stage,Action checkpoint){
        var changes=SyncReplacements(receipt).ToArray();
        if(changes.Length==0)return;
        string path=SyncBackupPath(receipt.Id),part=path+".part";
        if(File.Exists(path))return;
        DeleteTemporary(part);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        try{
            using(var stream=new FileStream(part,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var zip=new ZipArchive(stream,ZipArchiveMode.Create)){
                foreach(var file in changes){
                    if(checkpoint!=null)checkpoint();
                    string source=Safe.In(stage,Fingerprint(file.Path)+".rollback");
                    if(Safe.Hash(source)!=file.Expected)throw new IOException("O arquivo anterior mudou durante o backup: "+file.Path);
                    zip.CreateEntryFromFile(source,file.Path,CompressionLevel.Fastest);
                }
            }
            File.Move(part,path);
        }finally{DeleteTemporary(part);}
    }

    internal bool HasSyncBackup(string id){
        var receipt=Read(id);
        return receipt!=null&&receipt.Status=="installed"&&receipt.SyncBackup&&!receipt.SyncBackupRestored&&File.Exists(SyncBackupPath(id));
    }

    internal IEnumerable<Tuple<string,string,DateTime>> SyncBackups(){
        return AllReceipts(true,true).Where(receipt=>receipt.Status=="installed"&&receipt.SyncBackup&&!receipt.SyncBackupRestored)
            .Select(receipt=>new{Receipt=receipt,Path=SyncBackupPath(receipt.Id)}).Where(item=>File.Exists(item.Path))
            .Select(item=>Tuple.Create(item.Receipt.Id,item.Receipt.Manifest.Name,File.GetLastWriteTime(item.Path))).ToArray();
    }

    internal void RestoreSyncBackup(string id){
        var initial=Read(id);
        if(initial==null||!initial.SyncBackup)throw new IOException("Backup da sincronização ausente.");
        using(AcquireLock(initial.Manifest.Game)){
            Closed(initial.Manifest.Game);
            var receipt=Read(id);
            if(receipt.Status!="installed"||!receipt.SyncBackup||receipt.SyncBackupRestored)
                throw new IOException("Este backup não está disponível para restauração.");
            if(AllReceipts().Any(other=>other.Status=="preparing"||other.Status=="installing"))
                throw new IOException("Conclua a instalação interrompida antes de restaurar o backup.");
            string stage=Safe.In(destination,".mod-loader-restore-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            var restored=new List<Change>();
            var changes=SyncReplacements(receipt).ToArray();
            try{
                using(var zip=ZipFile.OpenRead(SyncBackupPath(id))){
                    if(zip.Entries.Count!=changes.Length)throw new IOException("O backup não corresponde ao recibo da sincronização.");
                    foreach(var file in changes){
                        string target=Target(file.Path),hash=HashOrNull(target);
                        if(file.Reverted||(hash!=file.After&&hash!=file.Expected))
                            throw new IOException("O arquivo mudou depois da sincronização: "+file.Path);
                        var entry=zip.GetEntry(file.Path);
                        if(entry==null||entry.Length>InstalledSnapshot.MaxFileBytes)throw new IOException("Arquivo ausente ou inválido no backup: "+file.Path);
                        string prepared=Safe.In(stage,Fingerprint(file.Path));
                        using(var input=entry.Open())
                        using(var output=new FileStream(prepared,FileMode.CreateNew,FileAccess.Write,FileShare.None))CopyBounded(input,output,entry.Length);
                        if(Safe.Hash(prepared)!=file.Expected)throw new IOException("O conteúdo do backup não confere: "+file.Path);
                        if(hash==file.After)Backup(target,Safe.In(stage,Fingerprint(file.Path)+".rollback"),file.After);
                    }
                }
                foreach(var file in changes){
                    Closed(receipt.Manifest.Game);
                    string current=Safe.In(stage,Fingerprint(file.Path)+".rollback");
                    if(!File.Exists(current))continue;
                    ReplaceChecked(Safe.In(stage,Fingerprint(file.Path)),Target(file.Path),file.Expected,file.After,Safe.In(stage,"replace"));
                    restored.Add(file);
                }
                foreach(var file in changes)file.Reverted=true;
                receipt.SyncBackupRestored=true;
                Save(receipt);
            }catch{
                foreach(var file in restored.AsEnumerable().Reverse()){
                    try{ReplaceChecked(Safe.In(stage,Fingerprint(file.Path)+".rollback"),Target(file.Path),file.After,file.Expected,Safe.In(stage,"replace"));}
                    catch(IOException){}catch(UnauthorizedAccessException){}
                }
                throw;
            }finally{CleanStage(stage);}
        }
    }
    // No payload hashing or scan of the game. Only authenticated receipt paths are
    // eligible; active rollback plans and uninstall originals remain untouched.
    internal bool CleanupCompletedArtifacts(string receiptId) {
        var initial=Read(receiptId);
        if(initial==null||initial.Status!="installed")return false;
        using(AcquireLock(initial.Manifest.Game)) {
            var receipt=Read(receiptId);
            if(receipt==null||receipt.Status!="installed")return false;
            string stage=Safe.In(destination,".mod-loader-snapshot-"+receipt.Id);
            Safe.NoLinks(stage);
            if(Directory.Exists(stage)) {
                foreach(var change in receipt.Files) {
                    DeleteTemporary(Safe.In(stage,Fingerprint(change.Path)));
                    DeleteTemporary(Safe.In(stage,Fingerprint(change.Path)+".rollback"));
                }
                DeleteEmpty(stage);
            }
            var activePaths=new HashSet<string>(receipt.Manifest.Files
                .Where(file=>file.Owners.Any(receipt.ActiveOwners.Contains)).Select(file=>file.Path),StringComparer.OrdinalIgnoreCase);
            string backups=Safe.In(records,"backups/"+receipt.Id);Safe.NoLinks(backups);
            if(Directory.Exists(backups)) {
                foreach(var change in receipt.Files) {
                    bool required=change.Before!=null&&change.Owned&&change.Applied&&!change.Reverted&&activePaths.Contains(change.Path);
                    if(!required)DeleteTemporary(BackupPath(receipt,change.Path));
                }
                DeleteEmpty(backups);
            }
            return true;
        }
    }
    static void DeleteTemporary(string path) {
        Safe.NoLinks(path);
        if(File.Exists(path))File.Delete(path);
    }
}
