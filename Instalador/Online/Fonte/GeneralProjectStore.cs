using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

internal sealed class GeneralProject {
    public string Id, Name;
    public string TemplateId, ReceivedTemplateId;
    public bool Legacy;
    public int WindowWidth, WindowHeight;
}

internal sealed class GeneralProjectIndex {
    public int Schema = 1;
    public int GalleryCoverWidth;
    public string Theme = "light-red", Language = "pt";
    public string DownloadFolder = OnlineDownloadWatch.DefaultFolder();
    public List<GeneralProject> Projects = new List<GeneralProject>();
}

internal sealed class GeneralProjectStore {
    const int MaxIndexBytes = 1048576;
    internal const string CyberpunkTemplate = "cyberpunk-2077";
    readonly object gate = new object();
    internal string Root { get; private set; }
    string IndexPath { get { return Path.Combine(Root, "projects.json"); } }

    internal GeneralProjectStore(string root) {
        if (String.IsNullOrWhiteSpace(root)) throw new IOException("A pasta dos projetos está vazia.");
        Root = Path.GetFullPath(root);
        Safe.NoLinks(Root);
    }

    internal string IndexFingerprint() {
        lock (gate) {
            Safe.NoLinks(IndexPath);
            return File.Exists(IndexPath) ? Safe.Hash(IndexPath) : "";
        }
    }

    internal GeneralProjectIndex Read(bool inspection=false) {
        lock (gate) {
            Safe.NoLinks(IndexPath);
            if (File.Exists(IndexPath)) {
                try {
                    using (var stream = new FileStream(IndexPath,FileMode.Open,FileAccess.Read,inspection?FileShare.ReadWrite|FileShare.Delete:FileShare.Read)) {
                        if (stream.Length > MaxIndexBytes) throw new IOException("O índice de projetos excede 1 MB.");
                        using (var reader = new StreamReader(stream)) {
                            var fields = Safe.Json.DeserializeObject(reader.ReadToEnd()) as Dictionary<string, object>;
                            if (fields == null || !fields.ContainsKey("Schema") || !fields.ContainsKey("Projects")) throw new IOException("Formato do índice de projetos inválido.");
                            var index = Safe.Json.ConvertToType<GeneralProjectIndex>(fields);
                            Validate(index);
                            return index;
                        }
                    }
                } catch (ArgumentException ex) { throw new IOException("Não foi possível ler o índice de projetos. O arquivo foi preservado.", ex); }
                catch (InvalidOperationException ex) { throw new IOException("Não foi possível ler o índice de projetos. O arquivo foi preservado.", ex); }
            }
            var initial = new GeneralProjectIndex();
            string previous = Path.Combine(Root, "lista.json");
            Safe.NoLinks(previous);
            if (File.Exists(previous)) {
                var legacy = new GeneralProject { Id = "legacy", Name = "Projeto anterior", Legacy = true };
                try {
                    var state = new GeneralModLibrary(previous).Load();
                    if (state != null) {
                        var selected = state.List.Presets.FirstOrDefault(item => item.Id == state.SelectedPreset);
                        if (selected != null) legacy.Name = selected.Name.Length > 120 ? selected.Name.Substring(0, 120).Trim() : selected.Name;
                        initial.Theme = state.Theme; initial.Language = state.Language;
                        initial.DownloadFolder = state.DownloadFolder;
                    }
                } catch (IOException) { }
                initial.Projects.Add(legacy);
                if(!inspection)Write(initial);
            }
            return initial;
        }
    }

    internal string CoverPath(GeneralProject project){return project==null?null:Safe.In(DataPath(project),"project-cover.png");}

    internal string DataPath(GeneralProject project) {
        ValidateProject(project);
        string path = project.Legacy ? Root : Safe.In(Root, "Projetos/" + project.Id);
        Safe.NoLinks(path);
        return path;
    }

    internal GeneralProject Create(string name, GeneralModList list, string theme, string language, string destination = null, string templateId = null, Action<string> prepare = null) {
        lock (gate) {
            name = ProjectName(name);
            ValidatePreferences(theme, language);
            list = list ?? new GeneralModList();
            GeneralModLibrary.ValidateList(list, true);
            var index = Read();
            if (templateId != null) {
                ValidateTemplate(templateId, name, false);
                var existing = index.Projects.FirstOrDefault(item => item.TemplateId == templateId);
                if (existing != null) return existing;
            }
            if (index.Projects.Count >= 200) throw new IOException("Use no máximo 200 projetos nesta biblioteca.");
            var project = new GeneralProject { Id = Guid.NewGuid().ToString("N"), Name = name, TemplateId = templateId };
            string data = DataPath(project);
            var state = new GeneralModState {
                List = list, Theme = theme, Language = language, Destination = destination,
                CoopCatalogMembershipApplied = templateId == CyberpunkTemplate,
                DownloadFolder = index.DownloadFolder,
                SelectedPreset = list.Presets.Count == 0 ? null : list.Presets[0].Id
            };
            GeneralPresetProfiles.Project(state);
            if(prepare!=null)prepare(data);
            new GeneralModLibrary(Path.Combine(data, "lista.json")).Save(state);
            index.Projects.Add(project);
            Write(index);
            return project;
        }
    }

    static bool SameDestination(string saved,string target){
        return !String.IsNullOrWhiteSpace(saved)&&String.Equals(Path.GetFullPath(saved).TrimEnd('\\'),
            Path.GetFullPath(target).TrimEnd('\\'),StringComparison.OrdinalIgnoreCase);
    }

    GeneralProject ReceivedTemplate(GeneralProjectIndex index,string template,string destination,out GeneralModState previous){
        var original=index.Projects.FirstOrDefault(item=>item.TemplateId==template);
        foreach(var candidate in index.Projects.Where(item=>item.TemplateId==template||item.ReceivedTemplateId==template)
            .OrderByDescending(item=>item==original)){
            var saved=Load(candidate);
            if(!SameDestination(saved.Destination,destination)&&!(candidate==original&&String.IsNullOrWhiteSpace(saved.Destination)))continue;
            previous=saved;
            return candidate;
        }
        previous=null;
        // Only the first installation owns the protected template. A second one stays editable and independent.
        return new GeneralProject{Id=Guid.NewGuid().ToString("N"),Name=original==null?"Cyberpunk 2077":"Cyberpunk 2077 (P2P)",
            TemplateId=original==null?template:null,ReceivedTemplateId=original==null?null:template};
    }

    internal GeneralProject CreateReceived(P2PSession session,string sourceData,FixedCatalog catalog){
        lock(gate){
            var index=Read();
            var id=session.Id.Substring(3);
            var source=new InstalledSnapshotInstaller(session.Destination,sourceData,catalog);
            HashSet<string> appliedOutputs;
            var manifest=source.ReadReceivedManifest(session.ReceiptId,out appliedOutputs);
            bool official=manifest.TemplateId==CyberpunkTemplate;
            GeneralModState previous=null;
            GeneralProject project;
            if(official)project=ReceivedTemplate(index,manifest.TemplateId,session.Destination,out previous);
            else{
                var existing=index.Projects.FirstOrDefault(item=>item.Id==id);
                if(existing!=null)return existing;
                var name=(manifest.ProjectName??manifest.Name).Trim();
                project=new GeneralProject{Id=id,Name=ProjectName(name.Substring(0,Math.Min(120,name.Length)).TrimEnd())};
            }
            if(previous==null&&index.Projects.Count>=200)throw new IOException("Use no máximo 200 projetos nesta biblioteca.");
            string data=DataPath(project);
            var list=GeneralPresetProfiles.Copy(session.ReviewedProject??manifest.Project??manifest.List);
            var receivedIds=new HashSet<string>(list.Presets.Select(preset=>preset.Id),StringComparer.Ordinal);
            var skipped=new HashSet<string>(source.ReadSkippedDestinations(session.ReceiptId),StringComparer.Ordinal);
            if(skipped.Count>0){
                string group=index.Language=="en"?"Not installed":"Não instalados";
                if(!list.Categories.Contains(group,StringComparer.OrdinalIgnoreCase))list.Categories.Add(group);
                foreach(var mod in list.Mods.Concat(list.Presets.Where(p=>p.Configurations!=null).SelectMany(p=>p.Configurations.Values)).Where(mod=>skipped.Contains(mod.Id)))mod.Category=group;
                foreach(var preset in list.Presets.Where(preset=>preset.ModIds.Any(skipped.Contains)))
                    if(!preset.Categories.Contains(group,StringComparer.OrdinalIgnoreCase))preset.Categories.Add(group);
            }
            if(previous!=null)MergeReceivedPreset(previous.List,list);
            else if(official&&manifest.TemplateSubset)MergeReceivedPreset(GeneralModLibrary.Seed(catalog,new ModImportItem[0]),list);
            var state=new GeneralModState{
                List=list,Theme=previous==null?index.Theme:previous.Theme,Language=previous==null?index.Language:previous.Language,
                Destination=previous!=null&&!String.IsNullOrWhiteSpace(previous.Destination)?previous.Destination:session.Destination,
                DownloadFolder=previous==null?index.DownloadFolder:previous.DownloadFolder,SelectedPreset=(manifest.Project??manifest.List).Presets.Select(preset=>preset.Id).FirstOrDefault(),
                CoopCatalogMembershipApplied=previous!=null&&previous.CoopCatalogMembershipApplied,
                BodyChoice=manifest.BodyChoice??(previous!=null&&manifest.TemplateSubset&&
                    !manifest.List.Mods.Any(mod=>GeneralModLibrary.IsHystBody(mod.Id))?previous.BodyChoice:null)
            };
            if(previous!=null){
                KeepReceivedBindings(previous,state);
                state.ManualUpdateMods=new List<string>(previous.ManualUpdateMods??new List<string>());
                if(String.Equals(previous.Destination,state.Destination,StringComparison.OrdinalIgnoreCase)){
                    state.SuppressedModRecovery=previous.SuppressedModRecovery??new List<string>();
                    state.RecoveredModIds=(previous.RecoveredModIds??new List<string>()).Where(savedId=>list.Mods.Any(mod=>mod.Id==savedId)).ToList();
                }
            }
            var receivedDefinitions=state.List.Mods.ToDictionary(m=>m.Id,StringComparer.Ordinal);
            GeneralPresetProfiles.Project(state);
            state.ReceivedPreset=state.SelectedPreset;
            BindReceivedVariants(state,manifest,session.ReceiptId,receivedDefinitions,manifest.ModsOnly||session.ReceiveOptions!=null&&session.ReceiveOptions.Exact);
            if(official)PreserveEditedPresets(previous,state,receivedIds);
            try{new ModOutputIndex(data,session.Destination).CaptureReceivedBaseline(session.Destination,manifest,appliedOutputs);}
            catch(IOException ex){OnlineDiagnostics.Failure("inventory.outputs.received",ex,"Registrar arquivos locais do receptor.");}
            catch(UnauthorizedAccessException ex){OnlineDiagnostics.Failure("inventory.outputs.received",ex,"Registrar arquivos locais do receptor.");}
            if(!String.Equals(Path.GetFullPath(sourceData),data,StringComparison.OrdinalIgnoreCase))
                source.CopyReceivedRecognition(session.ReceiptId,data);
            new GeneralModLibrary(Path.Combine(data,"lista.json")).Save(state);
            if(previous==null){index.Projects.Add(project);Write(index);}
            return project;
        }
    }

    internal static void BindReceivedVariants(GeneralModState state,InstalledSnapshotManifest manifest,string receipt,Dictionary<string,GeneralModEntry> receivedDefinitions=null,bool syncUpdatePreferences=false){
        var entries=state.List.Mods.ToDictionary(mod=>mod.Id,StringComparer.Ordinal);
        var manual=new HashSet<string>(manifest.ManualUpdateMods??Enumerable.Empty<string>(),StringComparer.Ordinal);
        if(manifest.ProjectManualUpdateMods!=null){
            var projectIds=new HashSet<string>(manifest.Project.Mods.Select(mod=>mod.Id),StringComparer.Ordinal);
            state.ManualUpdateMods.RemoveAll(projectIds.Contains);
            state.ManualUpdateMods.AddRange(manifest.ProjectManualUpdateMods.Where(entries.ContainsKey));
        }
        foreach(var mod in manifest.List.Mods){
            GeneralModEntry entry;
            if(!entries.TryGetValue(mod.Id,out entry))continue;
            if(!entry.Variants.Any(variant=>variant.Id==mod.DefaultVariant)){
                GeneralModEntry source;
                if(receivedDefinitions==null||!receivedDefinitions.TryGetValue(mod.Id,out source))continue;
                var sent=mod.Variants.Single();
                var alternate=source.Variants.FirstOrDefault(v=>v.Id==sent.Id&&GeneralModLibrary.SamePayload(v,sent));
                if(alternate==null)continue;
                entry.Variants.Add(GeneralPresetProfiles.Copy(alternate));
            }
            state.SnapshotReceipts[mod.Id+"/"+mod.DefaultVariant]=receipt;
            if(manual.Contains(mod.Id)){
                if(!state.ManualUpdateMods.Contains(mod.Id))state.ManualUpdateMods.Add(mod.Id);
            }else if(syncUpdatePreferences)state.ManualUpdateMods.Remove(mod.Id);
            if(entry.DefaultVariant==mod.DefaultVariant)state.ChosenVariants.Remove(mod.Id);
            else state.ChosenVariants[mod.Id]=mod.DefaultVariant;
        }
        if(manifest.ModsOnly){
            foreach(var mod in manifest.List.Mods){
                string binding;
                if(!entries.ContainsKey(mod.Id)||!state.SnapshotReceipts.TryGetValue(mod.Id+"/"+mod.DefaultVariant,out binding)||binding!=receipt)
                    throw new IOException(GeneralStyle.T("Não foi possível registrar o mod recebido: ","Could not register the received mod: ")+mod.Name);
            }
        }
        if(manifest.BodyChoice!=null)state.BodyChoice=manifest.BodyChoice;
    }

    static void MergeReceivedPreset(GeneralModList baseline,GeneralModList incoming){
        var mods=new HashSet<string>(incoming.Mods.Select(mod=>mod.Id),StringComparer.Ordinal);
        var presets=new HashSet<string>(incoming.Presets.Select(preset=>preset.Id),StringComparer.Ordinal);
        incoming.Mods.AddRange(baseline.Mods.Where(mod=>!mods.Contains(mod.Id)));
        incoming.Presets.AddRange(baseline.Presets.Where(preset=>!presets.Contains(preset.Id)));
        incoming.Categories=incoming.Categories.Concat(baseline.Categories).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        incoming.CategoryDescriptions=new Dictionary<string,string>(incoming.CategoryDescriptions,StringComparer.OrdinalIgnoreCase);
        foreach(var description in baseline.CategoryDescriptions)
            if(!incoming.CategoryDescriptions.ContainsKey(description.Key))incoming.CategoryDescriptions.Add(description.Key,description.Value);
        foreach(var group in baseline.AlternativeGroups)
            if(!incoming.AlternativeGroups.ContainsKey(group.Key)&&GeneralModLibrary.GroupColorAvailable(incoming,group.Key,group.Value.Color))
                incoming.AlternativeGroups.Add(group.Key,group.Value);
        var assigned=new HashSet<string>(incoming.Folders.SelectMany(folder=>folder.ModIds),StringComparer.Ordinal);
        foreach(var folder in baseline.Folders){
            var rest=folder.ModIds.Where(id=>!assigned.Contains(id)).ToList();
            if(rest.Count==0)continue;
            var match=incoming.Folders.FirstOrDefault(item=>item.Id==folder.Id);
            if(match!=null)match.ModIds.AddRange(rest);
            else incoming.Folders.Add(new GeneralModFolder{Id=folder.Id,Name=folder.Name,SingleSelection=folder.SingleSelection,ModIds=rest});
        }
    }

    static string PresetHash(GeneralModPreset preset){
        return GeneralUpdateOwnership.ReceiptFingerprint(preset);
    }

    static void PreserveEditedPresets(GeneralModState previous,GeneralModState state,HashSet<string> receivedIds){
        // Compare the exact persisted form, including normalized descriptions, groups and variant choices.
        GeneralModLibrary.PrepareForSave(state);
        foreach(var preset in state.List.Presets.Where(item=>receivedIds.Contains(item.Id)))
            state.ReceivedPresetHashes[preset.Id]=PresetHash(preset);
        if(previous==null)return;
        foreach(var local in previous.List.Presets){
            string last=null,current;
            if(previous.ReceivedPresetHashes!=null)previous.ReceivedPresetHashes.TryGetValue(local.Id,out last);
            if(!state.ReceivedPresetHashes.TryGetValue(local.Id,out current)){
                if(last!=null)state.ReceivedPresetHashes[local.Id]=last;
                continue;
            }
            // A host-only change replaces its own revision. A local edit survives under its own identity.
            string saved=PresetHash(local);
            if(saved==last||saved==current)continue;
            var copy=GeneralPresetProfiles.Copy(local);
            copy.Id=Guid.NewGuid().ToString("N");
            state.List.Presets.Add(copy);
        }
    }

    static void KeepReceivedBindings(GeneralModState previous,GeneralModState received){
        bool sameRoot=String.Equals(previous.Destination,received.Destination,StringComparison.OrdinalIgnoreCase);
        var original=previous.List.Mods.ToDictionary(mod=>mod.Id,StringComparer.Ordinal);
        foreach(var mod in received.List.Mods){
            GeneralModEntry before;
            if(!original.TryGetValue(mod.Id,out before))continue;
            foreach(var option in mod.Variants){
                var variant=GeneralModLibrary.BodyOption(received.BodyChoice,mod,option);
                var oldVariant=before.Variants.Where(item=>item.Id==variant.Id)
                    .Select(item=>GeneralModLibrary.BodyOption(previous.BodyChoice,before,item))
                    .SingleOrDefault(item=>item.Sources.SequenceEqual(variant.Sources,StringComparer.Ordinal));
                if(oldVariant==null)continue;
                bool sameRoutes=GeneralInstallRoutes.Same(oldVariant.InstallRoutes,variant.InstallRoutes);
                string owner=InstalledSnapshot.Owner(mod,variant),value;
                if(sameRoot&&sameRoutes&&previous.SnapshotReceipts.TryGetValue(owner,out value))received.SnapshotReceipts[owner]=value;
                for(int index=0;index<variant.Sources.Count;index++){
                    string slot=P2PPack.Slot(mod,variant,index);
                    if(previous.ResolvedDownloads.TryGetValue(slot,out value))received.ResolvedDownloads[slot]=value;
                    if(sameRoot&&sameRoutes&&previous.CyberpunkImports.TryGetValue(slot,out value))received.CyberpunkImports[slot]=value;
                }
            }
        }
    }

    internal void Edit(GeneralProject project,string name,Action<string> saveCover){
        lock(gate){
            var index=Read();var saved=Registered(index,project);
            if(saved.TemplateId!=null)throw new IOException("O projeto padrão não pode ser editado.");
            name=ProjectName(name);
            if(saveCover!=null)saveCover(DataPath(saved));
            saved.Name=name;Write(index);project.Name=name;
        }
    }

    internal void SaveWindowSize(GeneralProject project,int width,int height){
        lock(gate){
            var index=Read();
            var saved=Registered(index,project);
            if(saved.WindowWidth==width&&saved.WindowHeight==height)return;
            saved.WindowWidth=width;saved.WindowHeight=height;
            Write(index);
            project.WindowWidth=width;project.WindowHeight=height;
        }
    }

    internal GeneralProject Duplicate(GeneralProject source,string name,FixedCatalog catalog,GeneralModState edited=null,
        Action<string,GeneralModState> register=null){
        lock(gate){
            name=ProjectName(name);var index=Read();var registered=Registered(index,source);
            if(index.Projects.Count>=200)throw new IOException("Use no máximo 200 projetos nesta biblioteca.");
            if(edited!=null){
                string baseName=name.Substring(0,Math.Min(114,name.Length));
                for(int suffix=2;index.Projects.Any(item=>String.Equals(item.Name,name,StringComparison.OrdinalIgnoreCase));suffix++)
                    name=baseName+" ("+suffix+")";
            }
            var state=Safe.Json.Deserialize<GeneralModState>(Safe.Json.Serialize(edited??Load(source)));
            var copy=new GeneralProject{Id=Guid.NewGuid().ToString("N"),Name=name,WindowWidth=registered.WindowWidth,WindowHeight=registered.WindowHeight};
            string target=DataPath(copy),from=DataPath(source);
            string cover=CoverPath(source);
            if(File.Exists(cover))Safe.CopyAtomic(cover,Safe.In(target,"project-cover.png"),Safe.Hash(cover));
            DownloadCache.DuplicateSources(Path.Combine(from,"Cache"),Path.Combine(target,"Cache"));
            if(!String.IsNullOrWhiteSpace(state.Destination)&&Directory.Exists(state.Destination)){
                new GeneralModInstaller(state.Destination,Path.Combine(from,"Instalacoes")).DuplicateRecognition(Path.Combine(target,"Instalacoes"));
                new InstalledSnapshotInstaller(state.Destination,from,catalog).DuplicateRecognition(target);
                var links=new InventoryLinkStore(from,state.Destination).Load();
                if(links.Groups.Count>0||links.Ignored.Count>0)new InventoryLinkStore(target,state.Destination).Save(links);
            }else state.SnapshotReceipts.Clear();
            if(register!=null)register(target,state);
            new GeneralModLibrary(Path.Combine(target,"lista.json")).Save(state);
            index.Projects.Add(copy);Write(index);return copy;
        }
    }

    internal GeneralModState Load(GeneralProject project,bool inspection=false) {
        lock (gate) {
            var registered = Registered(Read(inspection), project);
            var state = new GeneralModLibrary(Path.Combine(DataPath(registered), "lista.json")).LoadForInspection(inspection);
            if (state == null) throw new IOException("O arquivo deste projeto não foi encontrado. Nenhum dado foi substituído.");
            state.TemplateId=registered.TemplateId;state.ProjectName=registered.Name;
            return state;
        }
    }

    internal void Delete(GeneralProject project) {
        lock (gate) {
            var index = Read();
            var registered = Registered(index, project);
            if (registered.TemplateId != null) throw new IOException("O projeto padrão faz parte do Mod Loader e não pode ser excluído.");
            index.Projects.Remove(registered);
            Write(index);
        }
    }

    internal void SaveGalleryCoverWidth(int width) {
        lock(gate){
            var index=Read();
            width=Math.Max(142,Math.Min(275,width));
            if(index.GalleryCoverWidth==width)return;
            index.GalleryCoverWidth=width;
            Write(index);
        }
    }

    internal void SavePreferences(string theme, string language, string downloadFolder = null) {
        lock (gate) {
            ValidatePreferences(theme, language);
            var index = Read(); index.Theme = theme; index.Language = language;
            if (downloadFolder != null) index.DownloadFolder = DownloadPath(downloadFolder, true);
            Write(index);
        }
    }

    static GeneralProject Registered(GeneralProjectIndex index, GeneralProject project) {
        ValidateProject(project);
        var registered = index.Projects.FirstOrDefault(item => item.Id == project.Id && item.Legacy == project.Legacy);
        if (registered == null) throw new IOException("O projeto não pertence à biblioteca de projetos salvos.");
        return registered;
    }

    void Write(GeneralProjectIndex index) {
        Validate(index);
        if (Encoding.UTF8.GetByteCount(Safe.Json.Serialize(index)) > MaxIndexBytes) throw new IOException("O índice de projetos excede 1 MB.");
        Safe.NoLinks(IndexPath);
        Safe.WriteJson(IndexPath, index);
    }

    static void Validate(GeneralProjectIndex index) {
        if (index == null || index.Schema != 1 || index.Projects == null || index.Projects.Count > 200) throw new IOException("Índice de projetos inválido.");
        ValidatePreferences(index.Theme, index.Language);
        index.DownloadFolder = DownloadPath(String.IsNullOrWhiteSpace(index.DownloadFolder) ? OnlineDownloadWatch.DefaultFolder() : index.DownloadFolder, false);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var templates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in index.Projects) {
            ValidateProject(project);
            if (!ids.Add(project.Id)) throw new IOException("O índice contém um projeto repetido.");
            if (project.TemplateId != null && !templates.Add(project.TemplateId)) throw new IOException("O índice contém um projeto padrão repetido.");
        }
    }

    static void ValidateProject(GeneralProject project) {
        if (project == null || (project.Legacy ? project.Id != "legacy" : !Regex.IsMatch(project.Id ?? "", @"\A[a-f0-9]{32}\z"))) throw new IOException("Identificador de projeto inválido.");
        project.Name = ProjectName(project.Name);
        ValidateTemplate(project.TemplateId, project.Name, project.Legacy);
        if(project.ReceivedTemplateId!=null&&(project.ReceivedTemplateId!=CyberpunkTemplate||project.TemplateId!=null||project.Legacy))
            throw new IOException("Origem do projeto recebido inválida.");
    }

    static void ValidateTemplate(string templateId, string name, bool legacy) {
        if (templateId == null) return;
        if (templateId != CyberpunkTemplate || name != "Cyberpunk 2077" || legacy)
            throw new IOException("Identidade ou nome do projeto padrão inválido.");
    }

    static string ProjectName(string name) {
        if (String.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(Char.IsControl)) throw new IOException("Informe um nome de projeto válido, com até 120 caracteres.");
        return name.Trim();
    }

    static void ValidatePreferences(string theme, string language) {
        if (theme != "light" && theme != "dark" && theme != "light-red" && theme != "black") throw new IOException("Tema de projeto inválido.");
        if (language != "pt" && language != "en") throw new IOException("Idioma de projeto inválido.");
    }

    static string DownloadPath(string folder, bool requireExisting) {
        if (folder == null || folder.Any(Char.IsControl) || !Regex.IsMatch(folder, @"\A[A-Za-z]:[\\/].+")) throw new IOException("Escolha uma pasta local absoluta para os downloads.");
        string full = Path.GetFullPath(folder).TrimEnd('\\');
        if (full.Length <= 3) throw new IOException("Escolha uma pasta de downloads, não a raiz do disco.");
        Safe.NoLinks(full);
        // A missing old folder must remain editable from Home; only a new choice needs to exist now.
        return requireExisting || Directory.Exists(full) ? new OnlineDownloadWatch(full).Folder : full;
    }
}
