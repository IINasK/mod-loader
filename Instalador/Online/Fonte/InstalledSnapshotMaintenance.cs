using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

public sealed partial class InstalledSnapshotInstaller {
    string SyncBackupPath(string id){return Safe.In(records,"p2p-backups/"+id+".zip");}
    static IEnumerable<Change> SyncReplacements(Receipt receipt){
        return receipt.Files.Where(file=>file.Expected!=null&&file.Expected!=file.After).Concat(receipt.Retired);
    }

    // The list is captured before writing the new package. Retrying cleanup
    // of an older operation can never delete a later backup.
    void RetireSyncBackups(Receipt receipt){
        if(!receipt.ManagedSyncBackup||!receipt.SyncBackup||receipt.Status!="installed")return;
        if(receipt.ReplacedSyncBackups!=null&&receipt.ReplacedSyncBackups.Length!=0&&File.Exists(SyncBackupPath(receipt.Id))){
            foreach(string id in receipt.ReplacedSyncBackups){
                if(id==receipt.Id||!File.Exists(SyncBackupPath(id)))continue;
                var previous=Read(id);
                if(previous!=null&&!previous.RestorePending&&previous.ManagedSyncBackup&&previous.SyncBackup&&previous.Status=="installed")
                    DeleteTemporary(SyncBackupPath(previous.Id));
            }
        }
        if(receipt.SyncBackupRestored||!RestorableChanges(receipt).Any())DeleteTemporary(SyncBackupPath(receipt.Id));
    }

    static IEnumerable<Change> RestorableChanges(Receipt receipt){
        var active=new HashSet<string>(receipt.ActiveOwners,StringComparer.Ordinal);
        var paths=new HashSet<string>(receipt.Manifest.Files.Where(f=>f.Owners.Any(active.Contains))
            .Select(f=>f.Path),StringComparer.OrdinalIgnoreCase);
        return SyncReplacements(receipt).Where(f=>!f.Reverted&&
            (f.RetiredOwner==null?paths.Contains(f.Path):active.Contains(f.RetiredOwner)));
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
        return receipt!=null&&receipt.Status=="installed"&&receipt.SyncBackup&&!receipt.SyncBackupRestored&&
            File.Exists(SyncBackupPath(id))&&RestorableChanges(receipt).Any();
    }

    internal IEnumerable<Tuple<string,string,DateTime>> SyncBackups(){
        return AllReceipts(true,true).Where(receipt=>receipt.Status=="installed"&&receipt.SyncBackup&&!receipt.SyncBackupRestored&&RestorableChanges(receipt).Any())
            .Select(receipt=>new{Receipt=receipt,Path=SyncBackupPath(receipt.Id)}).Where(item=>File.Exists(item.Path))
            .Select(item=>Tuple.Create(item.Receipt.Id,item.Receipt.Manifest.Name,File.GetLastWriteTime(item.Path))).ToArray();
    }

    internal void RestoreSyncBackup(string id,Action afterReplace=null){
        var initial=Read(id);
        if(initial==null||!initial.SyncBackup)throw new IOException("Backup da sincronização ausente.");
        using(AcquireLock(initial.Manifest.Game)){
            Closed(initial.Manifest.Game);
            var receipt=Read(id);
            if(receipt.Status!="installed"||!receipt.SyncBackup||receipt.SyncBackupRestored)
                throw new IOException("Este backup não está disponível para restauração.");
            if(AllReceipts().Any(other=>other.Status=="preparing"||other.Status=="installing"||other.RestorePending&&other.Id!=id))
                throw new IOException("Conclua a instalação interrompida antes de restaurar o backup.");
            var changes=RestorableChanges(receipt).ToArray();
            if(changes.Length==0)throw new IOException("Não há mais arquivos instalados a restaurar.");
            string stage=Safe.In(destination,".mod-loader-restore-"+receipt.Id);
            Safe.NoLinks(stage);
            bool resume=receipt.RestorePending;
            if(!resume&&Directory.Exists(stage))throw new IOException("A pasta de restauração já existe.");
            Directory.CreateDirectory(stage);
            var restored=new List<Change>();
            bool keep=resume;
            try{
                using(var zip=ZipFile.OpenRead(SyncBackupPath(id))){
                    if(zip.Entries.Count!=SyncReplacements(receipt).Count())throw new IOException("O backup não corresponde ao recibo da sincronização.");
                    foreach(var file in changes){
                        string target=Target(file.Path),hash=HashOrNull(target);
                        if(Directory.Exists(target)||hash!=file.After&&hash!=file.Expected)
                            throw new IOException("O arquivo mudou depois da sincronização: "+file.Path);
                        var entry=zip.GetEntry(file.Path);
                        if(entry==null||entry.Length>InstalledSnapshot.MaxFileBytes)throw new IOException("Arquivo ausente ou inválido no backup: "+file.Path);
                        string prepared=Safe.In(stage,Fingerprint(file.Path));
                        if(resume)DeleteTemporary(prepared);
                        using(var input=entry.Open())
                        using(var output=new FileStream(prepared,FileMode.CreateNew,FileAccess.Write,FileShare.None))CopyBounded(input,output,entry.Length);
                        if(Safe.Hash(prepared)!=file.Expected)throw new IOException("O conteúdo do backup não confere: "+file.Path);
                        string rollback=prepared+".rollback";
                        if(file.After!=null&&hash==file.After&&HashOrNull(rollback)!=file.After){
                            if(resume)DeleteTemporary(rollback);
                            Backup(target,rollback,file.After);
                        }
                    }
                }
                if(!resume){receipt.RestorePending=true;Save(receipt);}
                foreach(var file in changes){
                    Closed(receipt.Manifest.Game);
                    string current=Safe.In(stage,Fingerprint(file.Path)+".rollback");
                    if(HashOrNull(Target(file.Path))==file.Expected)continue;
                    if(file.After!=null&&!File.Exists(current))throw new IOException("A cópia de recuperação está ausente: "+file.Path);
                    if(file.After==null)CreateParents(file.Path,new List<string>());
                    ReplaceChecked(Safe.In(stage,Fingerprint(file.Path)),Target(file.Path),file.Expected,file.After,Safe.In(stage,"replace"));
                    restored.Add(file);
                    if(afterReplace!=null)afterReplace();
                }
                foreach(var file in changes)file.Reverted=true;
                receipt.SyncBackupRestored=true;
                receipt.RestorePending=false;
                Save(receipt);
                keep=false;
            }catch(Exception failure){
                foreach(var file in restored.AsEnumerable().Reverse()){
                    try{
                        if(file.After==null)DeleteChecked(Target(file.Path),file.Expected);
                        else ReplaceChecked(Safe.In(stage,Fingerprint(file.Path)+".rollback"),Target(file.Path),file.After,file.Expected,Safe.In(stage,"replace"));
                    }
                    catch(IOException){keep=true;}catch(UnauthorizedAccessException){keep=true;}
                }
                if(keep)throw new IOException("Restauração interrompida. Os arquivos de recuperação foram preservados. Tente restaurar o backup novamente.",failure);
                if(receipt.RestorePending||receipt.SyncBackupRestored){
                    var original=Read(id);
                    original.RestorePending=false;
                    Save(original);
                }
                throw;
            }finally{if(!keep)CleanStage(stage);}
            TryCleanup(()=>RetireSyncBackups(receipt));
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
            RetireSyncBackups(receipt);
            if(receipt.SyncBackupRestored)CleanStage(Safe.In(destination,".mod-loader-restore-"+receipt.Id));
            string stage=Safe.In(destination,".mod-loader-snapshot-"+receipt.Id);
            Safe.NoLinks(stage);
            if(Directory.Exists(stage)) {
                foreach(var change in receipt.Files.Concat(receipt.Retired)) {
                    DeleteTemporary(Safe.In(stage,Fingerprint(change.Path)));
                    DeleteTemporary(Safe.In(stage,Fingerprint(change.Path)+".rollback"));
                    DeleteTemporary(Safe.In(stage,"replace-"+Fingerprint(change.Path)));
                }
                DeleteEmpty(stage);
            }
            ReleaseUnusedOriginals(receipt);
            return true;
        }
    }
    void ReleaseUnusedOriginals(Receipt receipt){
        string backups=Safe.In(records,"backups/"+receipt.Id);
        Safe.NoLinks(backups);
        if(!Directory.Exists(backups)&&!receipt.Files.Any(f=>f.OriginalReceipt!=null))return;
        var candidates=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var file in receipt.Files){
            string path=OriginalPath(file.OriginalReceipt??receipt.Id,file.Path);
            if(File.Exists(path))candidates.Add(path);
        }
        if(candidates.Count==0)return;
        // Fail closed on an unreadable receipt. Pending transactions can share an original too.
        foreach(var owner in AllReceipts()){
            if(owner.Status=="rolledback")continue;
            var active=new HashSet<string>(owner.Manifest.Files.Where(f=>f.Owners.Any(owner.ActiveOwners.Contains))
                .Select(f=>f.Path),StringComparer.OrdinalIgnoreCase);
            foreach(var file in owner.Files)
                if(file.Before!=null&&file.Owned&&!file.Reverted&&active.Contains(file.Path))
                    candidates.Remove(OriginalPath(file.OriginalReceipt??owner.Id,file.Path));
            if(candidates.Count==0)return;
        }
        foreach(var path in candidates)DeleteTemporary(path);
        foreach(var folder in candidates.Select(path=>Path.GetDirectoryName(path)).Distinct())DeleteEmpty(folder);
    }
    static void DeleteTemporary(string path) {
        Safe.NoLinks(path);
        if(File.Exists(path))File.Delete(path);
    }
}
