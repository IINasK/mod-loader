using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

public static partial class InstalledSnapshot {
    static bool HasInstallRoutes(InstalledSnapshotManifest manifest) {
        return manifest.List.Mods.Concat(manifest.Project==null?Enumerable.Empty<GeneralModEntry>():manifest.Project.Mods)
            .SelectMany(mod=>mod.Variants).SelectMany(variant=>variant.WithNaturalOption()).Any(variant=>variant.InstallRoutes.Count>0);
    }

    internal static List<string> SkipMissingDestinations(InstalledSnapshotManifest manifest,FixedCatalog catalog,string game,Func<string[],bool> approveUserFolders) {
        if(manifest.Schema<2)return new List<string>();
        var unavailable=new HashSet<string>(StringComparer.Ordinal);
        var personal=new Dictionary<string,string[]>(StringComparer.Ordinal);
        foreach(var mod in manifest.List.Mods){
            var variant=mod.Variants.Single();
            try{
                GeneralInstallRoutes.CheckFolders(game,variant.InstallRoutes);
                string[] folders=GeneralInstallRoutes.ExternalFolders(game,variant.InstallRoutes);
                if(folders.Length>0)personal.Add(mod.Id,folders);
            }catch(DirectoryNotFoundException){unavailable.Add(mod.Id);}
        }
        if(personal.Count>0&&(approveUserFolders==null||!approveUserFolders(personal.Values.SelectMany(paths=>paths)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path=>path,StringComparer.OrdinalIgnoreCase).ToArray())))
            unavailable.UnionWith(personal.Keys);
        return SkipMods(manifest,catalog,unavailable);
    }

    internal static List<string> SkipMods(InstalledSnapshotManifest manifest,FixedCatalog catalog,HashSet<string> unavailable,bool protectSharedFiles=false){
        if(unavailable.Count==0)return new List<string>();
        var catalogOwnership=manifest.Game=="cyberpunk2077"?new SnapshotCatalogOwnership(catalog):null;
        bool changed;
        do{
            changed=false;
            if(protectSharedFiles){
                foreach(var file in manifest.Files.Where(f=>f.Owners.Count>1)){
                    var owners=file.Owners.Select(owner=>owner.Split('/')[0]).ToArray();
                    if(owners.Any(unavailable.Contains))
                        foreach(string id in owners)changed|=unavailable.Add(id);
                }
            }
            var availableRecipes=new HashSet<string>(manifest.List.Mods.Where(mod=>!unavailable.Contains(mod.Id))
                .Select(mod=>catalogOwnership==null?null:catalogOwnership.RecipeId(mod,mod.Variants.Single())).Where(id=>id!=null),StringComparer.Ordinal);
            foreach(var mod in manifest.List.Mods.Where(mod=>!unavailable.Contains(mod.Id))){
                var variant=mod.Variants.Single();
                if(variant.RequiredMods.Any(unavailable.Contains)||variant.CyberpunkId!=null&&
                    FixedRecipe(catalog,variant).Dependencies.Any(id=>!availableRecipes.Contains(id)))
                    changed|=unavailable.Add(mod.Id);
            }
        }while(changed);
        var skipped=manifest.List.Mods.Where(mod=>unavailable.Contains(mod.Id)).Select(mod=>mod.Id).ToList();
        var remaining=new HashSet<string>(manifest.List.Mods.Where(mod=>!unavailable.Contains(mod.Id))
            .Select(mod=>Owner(mod,mod.Variants.Single())),StringComparer.Ordinal);
        manifest.List.Mods.RemoveAll(mod=>unavailable.Contains(mod.Id));
        if(manifest.ManualUpdateMods!=null){
            manifest.ManualUpdateMods.RemoveAll(unavailable.Contains);
            if(manifest.ManualUpdateMods.Count==0)manifest.ManualUpdateMods=null;
        }
        if(!IncludesBodyChoice(manifest.List,manifest.BodyChoice))manifest.BodyChoice=null;
        foreach(var preset in manifest.List.Presets)preset.ModIds.RemoveAll(unavailable.Contains);GeneralPresetProfiles.Prune(manifest.List);
        foreach(var file in manifest.Files)file.Owners.RemoveAll(owner=>!remaining.Contains(owner));
        manifest.Files.RemoveAll(file=>file.Owners.Count==0);
        manifest.OutputScopes.RemoveAll(scope=>!remaining.Contains(scope.Owner));
        return skipped;
    }

    internal static int CountOutsidePack(InstalledSnapshotManifest manifest){
        if(manifest.Project==null)return 0;
        var included=new HashSet<string>(manifest.List.Mods.Select(GeneralModLibrary.ChoiceKey),StringComparer.Ordinal);
        var selected=manifest.ModsOnly?manifest.Project.Presets.FirstOrDefault():null;
        var members=selected==null?null:new HashSet<string>(selected.ModIds,StringComparer.Ordinal);
        return manifest.Project.Mods.Where(mod=>members==null||members.Contains(mod.Id))
            .Select(GeneralModLibrary.ChoiceKey).Distinct(StringComparer.Ordinal).Count(key=>!included.Contains(key));
    }
    internal static bool Uninstalled(GeneralModState state,GeneralModEntry mod,GeneralModVariant variant,FixedCatalog catalog,string root,string appData){
        string work=Owner(mod,variant);
        if(state.SnapshotReceipts.ContainsKey(work))return false;
        if(variant.CyberpunkId!=null){
            var recipe=FixedRecipe(catalog,variant);
            var paths=recipe.Id==NightCityDensity.ModId?NightCityDensity.KnownFiles(recipe):recipe.Files;
            var mapped=GeneralInstallRoutes.FixedPaths(catalog,recipe,variant.InstallRoutes);
            return paths.Where(f=>!f.UserData).Select(f=>f.Path).Concat(recipe.Files.Where(f=>!f.UserData).Select(f=>mapped[f.Path]))
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(path=>GeneralInstallRoutes.Resolve(root,path))
                .All(path=>!File.Exists(path)&&!Directory.Exists(path));
        }
        if(IsCyberpunk(root)&&HasManualHystFiles(mod.Id,root))return false;
        var engine=new GeneralModInstaller(root,Path.Combine(appData,"Instalacoes"));
        for(int i=0;i<variant.Sources.Count;i++){
            string key=P2PPack.Slot(mod,variant,i);
            if(engine.HasSnapshotRecord(key))return false;
            if(IsCyberpunk(root)){
                string id;if(P2PPack.TrySlot(state.CyberpunkImports,mod,variant,i,out id))return false;
                if(new FixedInstaller(catalog,root).HasSnapshotImportedRecord(mod.Id))return false;
            }else{
                string legacy=P2PPack.LegacySlot(mod,variant,i);
                if(legacy!=null&&engine.HasSnapshotRecord(legacy))return false;
            }
        }
        return true;
    }
    static void MakeSourcesPortable(GeneralModVariant variant,string modId){
        if(variant.CyberpunkId==null){
            variant.Sources=variant.Sources.Where(GeneralModDownload.IsWebSource).ToList();
            if(variant.Sources.Count==0)variant.Sources.Add("installed://"+modId+"/"+variant.Id);
        }
        if(variant.SourceInfo!=null)variant.SourceInfo=variant.SourceInfo.Where(pair=>variant.Sources.Contains(pair.Key)&&GeneralModDownload.IsWebSource(pair.Key)).ToDictionary(pair=>pair.Key,pair=>pair.Value);
    }

    static GeneralModList ProjectDefinition(GeneralModState state,GeneralModList installed,Dictionary<string,GeneralModWindow.SharedInstalledUpdate> updates,FixedCatalog catalog){
        var project=Clone(state.List);
        if(updates.Count>0)foreach(var entry in project.Mods.Concat(project.Presets.SelectMany(preset=>preset.Configurations.Values)))
            foreach(var option in entry.Variants){
                GeneralModWindow.SharedInstalledUpdate update;
                if(updates.TryGetValue(Owner(entry,option),out update))UseVerifiedUpdate(option,update,catalog);
            }
        foreach(var mod in project.Mods){
            mod.DetectedPaths.Clear();
            mod.DefaultVariant=Selected(state,mod);
            foreach(var variant in mod.Variants.SelectMany(option=>option.WithNaturalOption())){
                variant.CyberpunkId=null;
                variant.CyberpunkVariant=null;
                MakeSourcesPortable(variant,mod.Id);
            }
        }
        foreach(var item in installed.Mods){var mod=project.Mods.SingleOrDefault(m=>m.Id==item.Id);if(mod==null)project.Mods.Add(Clone(item));else {mod.DefaultVariant=item.DefaultVariant;foreach(var variant in item.Variants)if(!mod.Variants.Any(v=>v.Id==variant.Id))mod.Variants.Add(Clone(variant));}}
        project.Categories=project.Categories.Concat(installed.Categories).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach(var preset in project.Presets)foreach(var mod in preset.Configurations.Values) {
            mod.DetectedPaths.Clear();
            foreach(var variant in mod.Variants.SelectMany(v=>v.WithNaturalOption())) {
                variant.CyberpunkId=null;variant.CyberpunkVariant=null;MakeSourcesPortable(variant,mod.Id);
            }
        }
        project.Presets=project.Presets.OrderByDescending(p=>p.Id==state.SelectedPreset).ToList();
        return project;
    }
    static void ValidateProject(InstalledSnapshotManifest manifest,FixedCatalog catalog,bool localReceipt){
        var project=localReceipt?Clone(manifest.Project):manifest.Project;GeneralModLibrary.ValidateList(project,false);
        if(manifest.TemplateId!=null&&(manifest.TemplateId!=GeneralProjectStore.CyberpunkTemplate||manifest.Game!="cyberpunk2077"))
            throw new IOException("Identidade do projeto padrão inválida.");
        foreach(var mod in project.Mods.Concat(project.Presets.SelectMany(p=>p.Configurations.Values)))foreach(var variant in mod.Variants.SelectMany(option=>option.WithNaturalOption()))
            if(!variant.Sources.All(s=>GeneralModDownload.IsWebSource(s)||s=="installed://"+mod.Id+"/"+variant.Id))throw new IOException("Projeto contém caminhos privados de origem.");
        GeneralModLibrary.RestoreKnownMappings(project,GeneralModLibrary.Seed(catalog,new ModImportItem[0]),localReceipt);
        foreach(var installed in manifest.List.Mods){
            var mod=project.Mods.SingleOrDefault(m=>m.Id==installed.Id);
            if(mod==null||mod.DefaultVariant!=installed.DefaultVariant)throw new IOException("Projeto não corresponde aos mods transferidos.");
            var expected=installed.Variants.Single();
            var variant=GeneralModLibrary.BodyOption(manifest.BodyChoice,mod,mod.Variants.Single(v=>v.Id==mod.DefaultVariant));
            if(expected.CyberpunkId==NightCityDensity.ModId&&expected.CyberpunkVariant=="legacy-low"&&variant.Id=="legacy-low"&&variant.Sources.SequenceEqual(LegacyDensityVariant(catalog).Sources)){variant.CyberpunkId=expected.CyberpunkId;variant.CyberpunkVariant=expected.CyberpunkVariant;}
            if(!variant.Sources.SequenceEqual(expected.Sources)||!GeneralInstallRoutes.Same(variant.InstallRoutes,expected.InstallRoutes)||!variant.RequiredMods.SequenceEqual(expected.RequiredMods)||variant.CyberpunkId!=expected.CyberpunkId||variant.CyberpunkVariant!=expected.CyberpunkVariant)throw new IOException("Fontes do projeto divergem do pacote instalado: "+installed.Name+".");
        }
    }
}
