using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

public sealed class GeneralModList {
    public int Schema = 1;
    public string UncategorizedName = "Sem categoria", UncategorizedDescription;
    public List<string> Categories = new List<string>();
    public Dictionary<string, string> CategoryDescriptions = new Dictionary<string, string>();
    public List<GeneralModPreset> Presets = new List<GeneralModPreset>();
    public Dictionary<string,GeneralAlternativeGroup> AlternativeGroups = new Dictionary<string,GeneralAlternativeGroup>(StringComparer.Ordinal);
    public List<GeneralModEntry> Mods = new List<GeneralModEntry>();
    public List<GeneralModFolder> Folders = new List<GeneralModFolder>();
}

public sealed class GeneralModFolder {
    public string Id, Name;
    public bool SingleSelection;
    public List<string> ModIds = new List<string>();
}

public sealed class GeneralModPreset {
    public Dictionary<string,GeneralModEntry> Configurations = new Dictionary<string,GeneralModEntry>();
    public Dictionary<string,string> VariantChoices = new Dictionary<string,string>();
    public Dictionary<string,string> AlternativeChoices = new Dictionary<string,string>();
    public string BodyChoice;
    public Dictionary<string,GeneralAlternativeGroup> Groups = new Dictionary<string,GeneralAlternativeGroup>();
    public string Id, Name;
    public List<string> ModIds = new List<string>();
    public List<string> Categories = new List<string>();
}

public sealed class GeneralAlternativeGroup {
    public string Name, Color, DisplayName;
}

public sealed class GeneralModEntry {
    public string Id, Name, Category, DefaultVariant, AlternativeGroup;
    public string Description, DependencySource;
    public int DependencyFile;
    public List<string> Tags = new List<string>();
    public List<string> CompatibilityGroups = new List<string>();
    public bool Nsfw;
    public bool? NsfwOverride;
    public List<string> DetectedPaths = new List<string>();
    public List<GeneralModVariant> Variants = new List<GeneralModVariant>();
}

public sealed class GeneralModVariant {
    public string Id, Name, CyberpunkId, CyberpunkVariant;
    public string DisplayName, Category, Description;
    public List<string> Tags;
    public bool? Nsfw, NsfwOverride;
    public GeneralModVariant NaturalOption;
    public List<string> RequiredMods = new List<string>();
    public List<GeneralInstallRoute> InstallRoutes = new List<GeneralInstallRoute>();
    public List<string> OutputFolders = new List<string>();
    public List<string> CompatibilityGroups = new List<string>();
    public List<string> Sources = new List<string>();
    public List<string> References = new List<string>();
    public Dictionary<string,GeneralSourceInfo> SourceInfo = new Dictionary<string,GeneralSourceInfo>();

    internal List<string> PreviousCatalogSources;

    internal IEnumerable<GeneralModVariant> WithNaturalOption() {
        yield return this;
        if (NaturalOption != null) yield return NaturalOption;
    }
}

public sealed class GeneralModState {
    public int PresetStateVersion;
    public bool CoopCatalogMembershipApplied;
    public string AppliedPreset, AppliedPresetFingerprint;
    public string Destination, DownloadFolder;
    internal string TemplateId, ProjectName;
    internal bool TemplateSubset;
    public string Theme = "light", Language = "pt", SelectedPreset, BodyChoice, ReceivedPreset;
    public Dictionary<string,string> ReceivedPresetHashes = new Dictionary<string,string>();
    public GeneralModList List = new GeneralModList();
    public Dictionary<string, string> ChosenVariants = new Dictionary<string, string>();
    public Dictionary<string, string> ResolvedDownloads = new Dictionary<string, string>();
    public Dictionary<string, string> CyberpunkImports = new Dictionary<string, string>();
    public Dictionary<string, string> SnapshotReceipts = new Dictionary<string, string>();
    public List<string> SuppressedModRecovery = new List<string>();
    public List<string> RecoveredModIds = new List<string>();
    public List<string> ManualUpdateMods = new List<string>();
}

public sealed class GeneralModLibrary {
    const int MaxJsonBytes = 8000000;
    static readonly string[] CyberpunkCategories = {
        null, "Kit principal", "Núcleo e dependências", "Jogabilidade", "Lojas", "Veículos",
        "Roupas e acessórios", "Aparência", "Modo Foto", "Áudio", "Importados", "Outros"
    };
    internal const string BodyCategory = "Melhorias do corpo";
    internal const string VanillaFeetId = "mod-7049";
    internal const string BodyGroup = "hyst-femv-body";
    internal const string EbbBody = "hyst-ebb-rb", PushBody = "hyst-ebbp-rb", NaturalBody = "hyst-ebbn-rb";
    internal const string EclipseTattooId = "mod-33230";
    internal static bool IsHystBody(string id) { return id == EbbBody || id == PushBody; }
    internal static GeneralModVariant BodyOption(string bodyChoice, GeneralModEntry mod, GeneralModVariant variant) {
        return bodyChoice == NaturalBody && mod.Id == EbbBody ? variant.NaturalOption ?? variant : variant;
    }

    internal static bool SamePayload(GeneralModVariant left,GeneralModVariant right) {
        return left.Sources.SequenceEqual(right.Sources,StringComparer.Ordinal)&&
            GeneralInstallRoutes.Same(left.InstallRoutes,right.InstallRoutes);
    }

    internal static string InstallationKey(GeneralModEntry mod,GeneralModVariant variant) {
        var parent=mod.Id==EbbBody?mod.Variants.FirstOrDefault(item=>ReferenceEquals(item.NaturalOption,variant)):null;
        return mod.Id+"/"+(parent!=null&&!SamePayload(parent,variant)?"natural-":"")+variant.Id;
    }
    internal static bool IsFacialMod(string id) { return id.StartsWith("face-", StringComparison.Ordinal); }
    readonly string statePath;

    public GeneralModLibrary(string statePath) {
        this.statePath = Path.GetFullPath(statePath);
    }

    public GeneralModState Load(){return LoadForInspection(false);}
    internal GeneralModState LoadForInspection(bool inspection) {
        Safe.NoLinks(statePath);
        if (!File.Exists(statePath)) return null;
        var state = Read<GeneralModState>(statePath, inspection,"List");
        ValidateList(state.List, true);
        ValidateChoices(state);
        RetiredPackEntries.Remove(state);
        ApplyAuditedAdultFlags(state.List);
        GeneralPresetProfiles.Initialize(state);
        GeneralPresetProfiles.Project(state);
        return state;
    }

    public void Save(GeneralModState state) {
        PrepareForSave(state);
        Write(statePath, state);
    }

    internal static void PrepareForSave(GeneralModState state) {
        if (state == null) throw new IOException("Estado do Mod Loader inválido.");
        GeneralPresetProfiles.Capture(state);
        ValidateList(state.List, true);
        ValidateChoices(state);
        ApplyAuditedAdultFlags(state.List);
        GeneralPresetProfiles.Capture(state);
    }

    public void Export(string path, GeneralModList list, string selectedPreset = null) {
        ValidateList(list, true);
        ApplyAuditedAdultFlags(list);
        string fullPath = Path.GetFullPath(path);
        if (String.Equals(fullPath, statePath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Escolha outro nome para a lista exportada.");
        Write(fullPath, new {
            list.Schema, list.Categories, list.CategoryDescriptions, Presets=list.Presets.OrderByDescending(preset=>preset.Id==selectedPreset).Select(ExportPreset).ToList(), list.UncategorizedName, list.UncategorizedDescription, list.AlternativeGroups, list.Folders,
            Mods = list.Mods.Select(mod => new {
                mod.Id, mod.Name, mod.Category, mod.DefaultVariant, mod.Description, mod.Tags, mod.CompatibilityGroups, mod.Nsfw, mod.NsfwOverride, mod.AlternativeGroup, mod.DependencySource, mod.DependencyFile,
                Variants = mod.Variants.Select(ExportVariant).ToList()
            }).ToList()
        });
    }

    static object ExportPreset(GeneralModPreset preset) {
        return new {preset.Id,preset.Name,preset.ModIds,preset.Categories,preset.VariantChoices,preset.AlternativeChoices,preset.BodyChoice,preset.Groups,
            Configurations=preset.Configurations.ToDictionary(pair=>pair.Key,pair=>ExportPresetMod(pair.Value))};
    }
    static object ExportPresetMod(GeneralModEntry mod) {
        return new {mod.Id,mod.Name,mod.Category,mod.DefaultVariant,mod.Description,mod.Tags,mod.CompatibilityGroups,mod.Nsfw,mod.NsfwOverride,mod.AlternativeGroup,mod.DependencySource,mod.DependencyFile,
            Variants=mod.Variants.Select(ExportVariant).ToList()};
    }
    static object ExportVariant(GeneralModVariant variant) {
        return new {
            variant.Id, variant.Name, variant.Sources, variant.References, variant.SourceInfo, variant.CompatibilityGroups, variant.RequiredMods, variant.InstallRoutes,
            variant.DisplayName, variant.Category, variant.Description, variant.Tags, variant.Nsfw, variant.NsfwOverride,
            NaturalOption = variant.NaturalOption == null ? null : ExportVariant(variant.NaturalOption)
        };
    }

    internal static List<string> ValidateCompatibilityGroups(IEnumerable<string> groups) {
        var valid = (groups ?? Enumerable.Empty<string>()).Select(group => RequiredText(group, 18, "Grupo"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (valid.Count > 12 || valid.Any(group => group.Contains(",")))
            throw new IOException("Use até 12 grupos de 18 caracteres, separados por vírgulas.");
        return valid;
    }

    internal static string ChoiceKey(GeneralModEntry mod) {
        return mod.AlternativeGroup==null?"mod/"+mod.Id:"choice/"+mod.AlternativeGroup;
    }

    internal static string GroupDefaultName(string id) {
        return id==BodyGroup?GeneralStyle.T("Corpo","Body"):GeneralStyle.T("Alternativas","Alternatives");
    }

    internal static bool GroupBodyOptions(GeneralModList list) {
        if(!list.Mods.Any(mod=>IsHystBody(mod.Id)))return false;
        bool changed=false;
        foreach(var body in list.Mods.Where(mod=>IsHystBody(mod.Id))){
            if(body.AlternativeGroup!=BodyGroup){body.AlternativeGroup=BodyGroup;changed=true;}
            foreach(string tag in new[]{"Appearance","Body"}){
                if(body.Tags.Count<32&&!body.Tags.Contains(tag,StringComparer.OrdinalIgnoreCase)){body.Tags.Add(tag);changed=true;}
            }
        }
        var feet=list.Mods.FirstOrDefault(mod=>mod.Id==VanillaFeetId&&mod.AlternativeGroup==BodyGroup);
        if(feet!=null){feet.AlternativeGroup=null;changed=true;}
        return changed;
    }

    internal static bool GroupColorAvailable(GeneralModList list,string groupId,string color) {
        return !list.AlternativeGroups.Any(pair=>pair.Key!=groupId&&String.Equals(pair.Value.Color,color,StringComparison.OrdinalIgnoreCase));
    }

    internal static string DefaultGroupColor(GeneralModList list,string id) {
        int seed=PackCoverage.CategoryColor(id).ToArgb() & 0xffffff;
        for(int offset=0;;offset++){
            int shade=(seed+offset*191)&4095;
            string color="#"+(220+shade%16).ToString("X2")+(141+shade/16%32).ToString("X2")+(9+shade/512*5).ToString("X2");
            if(GroupColorAvailable(list,id,color))return color;
        }
    }

    static void ValidateAlternativeGroups(GeneralModList list) {
        var source=list.AlternativeGroups??new Dictionary<string,GeneralAlternativeGroup>();
        if(source.Count>1000)throw new IOException("A lista contém grupos demais.");
        var ids=list.Mods.Select(mod=>mod.AlternativeGroup).Where(id=>id!=null).Distinct(StringComparer.Ordinal).OrderBy(id=>id,StringComparer.Ordinal).ToList();
        list.AlternativeGroups=new Dictionary<string,GeneralAlternativeGroup>(StringComparer.Ordinal);
        foreach(string id in ids){
            GeneralAlternativeGroup group;
            if(!source.TryGetValue(id,out group))continue;
            if(group==null||!Regex.IsMatch(group.Color??"",@"\A#[0-9a-fA-F]{6}\z")||!GroupColorAvailable(list,id,group.Color))
                throw new IOException("Use uma cor diferente para cada grupo.");
            string name=String.IsNullOrWhiteSpace(group.Name)?null:RequiredText(group.Name,18,"Grupo");
            string displayName=String.IsNullOrWhiteSpace(group.DisplayName)?null:RequiredText(group.DisplayName,300,"Nome do grupo");
            list.AlternativeGroups.Add(id,new GeneralAlternativeGroup{Name=name,Color=group.Color.ToUpperInvariant(),DisplayName=displayName});
        }
        foreach(string id in ids.Where(id=>!list.AlternativeGroups.ContainsKey(id)))
            list.AlternativeGroups.Add(id,new GeneralAlternativeGroup{Color=DefaultGroupColor(list,id)});
    }

    internal static void AssociateAlternative(GeneralModEntry entry, GeneralModEntry other) {
        if (other == null) { entry.AlternativeGroup = null; return; }
        if (entry.Id == other.Id) throw new IOException("Escolha outro mod para associar.");
        if (String.IsNullOrEmpty(other.AlternativeGroup)) other.AlternativeGroup = Guid.NewGuid().ToString("N");
        entry.AlternativeGroup = other.AlternativeGroup;
    }
    public static void DeleteCategory(GeneralModList list, string category) {
        string requested = RequiredText(category, 120, "Categoria");
        ValidateList(list, true);
        string existing = list.Categories.FirstOrDefault(item => String.Equals(item, requested, StringComparison.OrdinalIgnoreCase));
        if (existing == null) throw new IOException("A categoria não pertence à lista. O grupo sem categoria não pode ser excluído.");
        var entries = list.Mods.Concat(list.Presets.SelectMany(p => p.Configurations.Values)).ToArray();
        foreach (var mod in entries.Where(item => String.Equals(item.Category, existing, StringComparison.OrdinalIgnoreCase)))
            mod.Category = null;
        foreach (var option in entries.SelectMany(mod => mod.Variants).SelectMany(variant => variant.WithNaturalOption()))
            if (String.Equals(option.Category, existing, StringComparison.OrdinalIgnoreCase)) option.Category = "";
        list.Categories.Remove(existing);
        list.CategoryDescriptions.Remove(existing);
        foreach (var preset in list.Presets) preset.Categories.RemoveAll(item => String.Equals(item, existing, StringComparison.OrdinalIgnoreCase));
    }

    public GeneralModList Import(string path) {
        var list = Read<GeneralModList>(Path.GetFullPath(path), "Schema", "Categories", "Mods");
        ValidateList(list, false);
        RetiredPackEntries.Remove(list);
        ApplyAuditedAdultFlags(list);
        return list;
    }

    public static void RestoreKnownMappings(GeneralModList list, GeneralModList trustedSeed) {
        RestoreKnownMappings(list,trustedSeed,false);
    }
    internal static void RestoreKnownMappings(GeneralModList list, GeneralModList trustedSeed, bool keepHistoricalEntries) {
        ValidateList(list, false);
        if(!keepHistoricalEntries)RetiredPackEntries.Remove(list);
        foreach(var preset in list.Presets.Where(p=>p.Configurations.Count>0))
            RestoreKnownMappings(new GeneralModList{Categories=list.Categories,AlternativeGroups=list.AlternativeGroups,Mods=preset.Configurations.Values.ToList()},trustedSeed,keepHistoricalEntries);
        var byId = trustedSeed.Mods.ToDictionary(mod => mod.Id, StringComparer.Ordinal);
        foreach (var entry in list.Mods) {
            GeneralModEntry trusted;
            if (!byId.TryGetValue(entry.Id, out trusted)) continue;
            if (entry.Id == EquipmentExOptions.ModId && trusted.Variants.Any(v => v.Id == EquipmentExOptions.StockId)) {
                var old = entry.Variants.SingleOrDefault(v => v.Id == EquipmentExOptions.WeaveId);
                var stock = trusted.Variants.Single(v => v.Id == EquipmentExOptions.StockId);
                var weave = trusted.Variants.Single(v => v.Id == EquipmentExOptions.WeaveId);
                bool oldStock = old != null && old.Sources.SequenceEqual(stock.Sources, StringComparer.Ordinal);
                bool official = oldStock || old != null && old.Sources.SequenceEqual(weave.Sources, StringComparer.Ordinal)
                    || entry.Variants.Any(v => v.Id == stock.Id && v.Sources.SequenceEqual(stock.Sources, StringComparer.Ordinal));
                if (oldStock) old.Sources = weave.Sources.ToList();
                if (official) {
                    foreach (var option in trusted.Variants) {
                        var saved = entry.Variants.SingleOrDefault(v => v.Id == option.Id);
                        if (saved == null) entry.Variants.Add(Safe.Json.Deserialize<GeneralModVariant>(Safe.Json.Serialize(option)));
                        else if (saved.Sources.SequenceEqual(option.Sources, StringComparer.Ordinal)) saved.Name = option.Name;
                    }
                    if (entry.Name == "Equipment-EX + WEAVE") entry.Name = trusted.Name;
                }
            }
            foreach (var variant in entry.Variants) {
                var original = trusted.Variants.FirstOrDefault(candidate => candidate.Id == variant.Id && candidate.Sources.SequenceEqual(variant.Sources, StringComparer.Ordinal));
                if(original==null&&entry.Id=="NightCoop"&&NightCoopRelease.IsPriorSource(variant.Sources)){
                    original=trusted.Variants.SingleOrDefault(candidate=>candidate.Id==variant.Id&&candidate.Sources.SequenceEqual(new[]{NightCoopRelease.Url}));
                    if(original!=null){variant.Sources=original.Sources.ToList();variant.SourceInfo.Clear();}
                }
                if(original==null){
                    original=trusted.Variants.SingleOrDefault(candidate=>candidate.Id==variant.Id&&candidate.PreviousCatalogSources!=null&&
                        variant.Sources.SequenceEqual(candidate.PreviousCatalogSources,StringComparer.Ordinal));
                    if(original!=null){variant.Sources=original.Sources.ToList();variant.SourceInfo.Clear();}
                }
                if(original==null&&entry.Id==NightCityDensity.ModId&&variant.Id=="legacy-low")original=trusted.Variants.FirstOrDefault(candidate=>candidate.CyberpunkVariant=="medium"&&candidate.Sources.SequenceEqual(variant.Sources,StringComparer.Ordinal));
                if (original == null) continue;
                variant.CyberpunkId = original.CyberpunkId;
                variant.CyberpunkVariant = entry.Id==NightCityDensity.ModId&&variant.Id=="legacy-low"?"legacy-low":original.CyberpunkVariant;
            }
        }
    }

    static readonly Lazy<GeneralModList> CoopCatalog=new Lazy<GeneralModList>(()=>{
        using(var reader=new StreamReader(typeof(GeneralModLibrary).Assembly.GetManifestResourceStream("ModLoader.CoopMods.json")))
            return Safe.Json.Deserialize<GeneralModList>(reader.ReadToEnd());
    });

    internal static bool MergeBuiltInEntries(GeneralModState state,GeneralModList seed){
        var removed=new HashSet<string>(state.SuppressedModRecovery??Enumerable.Empty<string>(),StringComparer.Ordinal);
        var added=seed.Mods.Where(item=>!removed.Contains(item.Id)&&!state.List.Mods.Any(current=>current.Id==item.Id)).ToArray();
        if(added.Length>0){
            state.List.Mods.AddRange(added);
            foreach(var category in seed.Categories)
                if(!state.List.Categories.Contains(category))state.List.Categories.Add(category);
            foreach(var reference in seed.Presets){
                var saved=state.List.Presets.FirstOrDefault(preset=>preset.Id==reference.Id);
                if(saved!=null)saved.ModIds.AddRange(added.Where(item=>reference.ModIds.Contains(item.Id)&&!saved.ModIds.Contains(item.Id)).Select(item=>item.Id));
            }
        }
        return IncludeCoopCatalogMembers(state)||added.Length>0;
    }

    static bool IncludeCoopCatalogMembers(GeneralModState state){
        if(state.CoopCatalogMembershipApplied||!String.IsNullOrEmpty(state.ReceivedPreset))return false;
        var preset=state.List.Presets.FirstOrDefault(item=>item.Id=="all");
        if(preset==null)return false;
        foreach(var reference in CoopCatalog.Value.Mods){
            if(state.List.Mods.Any(item=>item.Id==reference.Id)&&
                !state.List.Presets.Any(item=>item.ModIds.Contains(reference.Id))&&
                !(state.SuppressedModRecovery??new List<string>()).Contains(reference.Id))
                preset.ModIds.Add(reference.Id);
        }
        state.CoopCatalogMembershipApplied=true;
        return true;
    }

    public static GeneralModList Seed(FixedCatalog catalog, IEnumerable<ModImportItem> items) {
        var list = new GeneralModList { Categories = CyberpunkCategories.Skip(1).ToList() };
        list.Categories.AddRange(new[]{"Roupas femininas","Roupas masculinas","Roupas para ambas",BodyCategory});
        foreach (var mod in catalog.Packages.Where(mod => String.IsNullOrWhiteSpace(mod.BlockedReason))) {
            var fit=ModCategories.Supports(mod.Id,ClothingFit.Both)?"Roupas para ambas":
                ModCategories.Supports(mod.Id,ClothingFit.Feminine)?"Roupas femininas":
                ModCategories.Supports(mod.Id,ClothingFit.Masculine)?"Roupas masculinas":null;
            var entry = new GeneralModEntry {
                Id = mod.Id, Name = mod.Name, Description = mod.Description,
                Category = IsFacialMod(mod.Id) || mod.Id == EclipseTattooId ? BodyCategory : fit??CyberpunkCategories[(int)ModCategories.CategoryOf(mod.Id, mod.Profile)],
                DefaultVariant = mod.DensityProfiles == null ? "default" : "low"
            };
            if (EquipmentExOptions.Available(mod)) {
                entry.Name = "Equipment-EX";
                var stock = EquipmentExOptions.Resolve(mod, EquipmentExOptions.StockId);
                entry.Variants.Add(FromFixed(mod.Id, EquipmentExOptions.WeaveId, "Com WEAVE (padrão)", mod.Assets, null));
                entry.Variants.Add(FromFixed(mod.Id, EquipmentExOptions.StockId, "Original (sem WEAVE)", stock.Assets, EquipmentExOptions.StockId));
                list.Mods.Add(entry);
                continue;
            }
            if (mod.DensityProfiles == null) {
                var variant=FromFixed(mod.Id, "default", "Principal", mod.Assets, null);
                if(mod.PreviousRelease!=null)variant.PreviousCatalogSources=mod.PreviousRelease.Assets.Select(asset=>asset.Url).ToList();
                entry.Variants.Add(variant);
            } else {
                foreach (var profile in mod.DensityProfiles)
                    entry.Variants.Add(FromFixed(mod.Id, profile.Id, profile.Name, profile.Assets, profile.Id));
            }
            list.Mods.Add(entry);
        }
        if (list.Mods.Any(mod => mod.Id == "face-16930-99414")) {
            using (var reader = new StreamReader(typeof(GeneralModLibrary).Assembly.GetManifestResourceStream("ModLoader.Hyst.modloader.json"))) {
                var hyst = Safe.Json.Deserialize<GeneralModList>(reader.ReadToEnd());
                list.Mods.AddRange(hyst.Mods.Where(mod => IsHystBody(mod.Id)));
            }
        }
        foreach (var item in items.Where(item => item.Kind == "Arquivo"&&!RetiredPackEntries.PreparedArchive(item))) {
            list.Mods.Add(new GeneralModEntry {
                Id = item.Id, Name = item.Name, Category = CyberpunkCategories[(int)ModCategory.Imported], DefaultVariant = "default",
                Variants = new List<GeneralModVariant> { new GeneralModVariant {
                    Id = "default", Name = "Principal", Sources = new List<string> { item.Source }
                } }
            });
        }
        foreach(var entry in CoopCatalog.Value.Mods){
            if(list.Mods.Any(mod=>mod.Id==entry.Id)||!entry.Variants.Single().RequiredMods.All(id=>list.Mods.Any(mod=>mod.Id==id)))continue;
            if(!list.Categories.Contains(entry.Category))list.Categories.Add(entry.Category);
            list.Mods.Add(Safe.Json.Deserialize<GeneralModEntry>(Safe.Json.Serialize(entry)));
        }
        GroupBodyOptions(list);
        list.Presets.Add(new GeneralModPreset { Id = "all", Name = "Com DLC Phantom Liberty", ModIds = list.Mods.Select(mod => mod.Id).ToList() });
        list.Presets.Add(new GeneralModPreset {
            Id = "no-pl", Name = "Sem DLC Phantom Liberty",
            ModIds = catalog.Packages.Where(mod => String.IsNullOrWhiteSpace(mod.BlockedReason) &&
                FixedData.Expand(catalog, new[] { mod.Id }).All(dependency => !GameEdition.NeedsPL(dependency) && String.IsNullOrWhiteSpace(dependency.BlockedReason)))
                .Select(mod => mod.Id).Concat(list.Mods.Where(mod => IsHystBody(mod.Id)).Select(mod => mod.Id)).ToList()
        });
        ValidateList(list, true);
        ApplyAuditedAdultFlags(list);
        return list;
    }

    internal static bool NeedsDependencyVersion(GeneralModEntry mod,GeneralModVariant variant) {
        if(mod.DependencySource==null)return false;
        var expected=GeneralNexusLink.Parse(mod.DependencySource);
        var links=variant.Sources.Select(GeneralNexusLink.Parse)
            .Where(link=>link!=null&&link.Game==expected.Game&&link.Mod==expected.Mod).ToList();
        return !links.Any(link=>link.File>0&&(mod.DependencyFile==0||link.File==mod.DependencyFile))||links.Any(link=>link.File==0);
    }

    static void ApplyAuditedAdultFlags(GeneralModList list) {
        foreach(var mod in list.Mods) {
            var options = mod.Variants.SelectMany(variant => variant.WithNaturalOption());
            mod.Nsfw=mod.NsfwOverride??(mod.Nsfw||options.SelectMany(variant=>variant.Sources).Any(GeneralNexusInfo.IsAuditedAdultSource));
            foreach (var option in options)
                if (option.Nsfw.HasValue || option.NsfwOverride.HasValue)
                    option.Nsfw = option.NsfwOverride ?? (option.Nsfw.GetValueOrDefault() || option.Sources.Any(GeneralNexusInfo.IsAuditedAdultSource));
        }
    }

    static GeneralModVariant FromFixed(string modId, string variantId, string name, List<FixedAsset> assets, string density) {
        var sources = assets.Select(asset => asset.ModId == 0 ? asset.Url :
            "https://www.nexusmods.com/cyberpunk2077/mods/" + asset.ModId + "?tab=files&file_id=" + asset.FileId);
        return new GeneralModVariant {
            Id = variantId, Name = name, CyberpunkId = modId, CyberpunkVariant = density,
            Sources = sources.Distinct(StringComparer.Ordinal).ToList()
        };
    }

    public static string ValidateSource(string source) {
        string value = RequiredText(source, 4096, "Fonte do mod");
        if(GeneralModDownload.IsInstalledSource(value))return value;
        if(GeneralModFolderSource.IsSource(value)||Directory.Exists(value))return GeneralModFolderSource.Normalize(value);
        if (GeneralModDownload.IsArchivePath(value)) return Path.GetFullPath(value);
        if (!GeneralModDownload.IsWebSource(value))
            throw new IOException("Use uma pasta local de mod, o caminho completo de um ZIP, RAR ou 7z, ou um link HTTPS público.");
        var uri = new Uri(value);
        if (uri.Fragment.Length != 0) throw new IOException("Use o endereço público sem o trecho depois de #.");
        if (uri.Query.Length != 0 && !IsPublicNexusQuery(uri))
            throw new IOException("Use o link público sem parâmetros de sessão, assinatura ou outros dados privados.");
        return uri.AbsoluteUri;
    }

    internal static bool ValidReference(string url){
        if(!GeneralModDownload.IsWebSource(url))return false;
        var uri=new Uri(url);
        return uri.Fragment.Length==0&&(uri.Query.Length==0||IsPublicNexusQuery(uri)||GeneralGithubLink.Parse(url)!=null);
    }

    internal static void NormalizeSources(GeneralModVariant variant){
        var info=new Dictionary<string,GeneralSourceInfo>();foreach(var pair in variant.SourceInfo)info[ValidateSource(pair.Key)]=pair.Value;
        variant.Sources=variant.Sources.Select(ValidateSource).Distinct().ToList();variant.SourceInfo=info;
    }

    static bool IsPublicNexusQuery(Uri uri) {
        if (!(uri.Host == "www.nexusmods.com" || uri.Host == "nexusmods.com") || !uri.IsDefaultPort ||
            !Regex.IsMatch(uri.AbsolutePath, @"^/(?:[a-z]{2}/)?(?:games/)?[a-z0-9][a-z0-9_-]{0,99}/mods/[0-9]+/?$", RegexOptions.IgnoreCase)) return false;
        var parameters = new HashSet<string>(StringComparer.Ordinal);
        foreach (string pair in uri.Query.Substring(1).Split('&')) {
            string[] parts = pair.Split('=');
            if (parts.Length != 2 || !parameters.Add(parts[0])) return false;
            if (parts[0] == "file_id" && Regex.IsMatch(parts[1], @"^[1-9][0-9]{0,9}$")) continue;
            if (parts[0] == "tab" && Regex.IsMatch(parts[1], @"^(files|description|posts|images|logs|bugs|stats|videos)$")) continue;
            return false;
        }
        return true;
    }

    internal static void ValidateList(GeneralModList list, bool trustRecipes) {
        if (list == null || list.Schema != 1 || list.Mods == null || list.Mods.Count > 1000 || list.Categories == null || list.Categories.Count > 1000)
            throw new IOException("A lista de mods está inválida ou excede o limite.");
        list.UncategorizedName = String.IsNullOrWhiteSpace(list.UncategorizedName) ? "Sem categoria" : RequiredText(list.UncategorizedName, 120, "Nome do grupo sem categoria");
        list.UncategorizedDescription = OptionalDescription(list.UncategorizedDescription);
        var categories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < list.Categories.Count; index++) {
            string category = RequiredText(list.Categories[index], 120, "Categoria");
            if (categories.ContainsKey(category)) throw new IOException("A lista contém categorias repetidas.");
            categories.Add(category, category);
            list.Categories[index] = category;
        }
        if (list.CategoryDescriptions == null) list.CategoryDescriptions = new Dictionary<string, string>();
        if (list.CategoryDescriptions.Count > 1000) throw new IOException("A lista contém descrições de categorias demais.");
        var descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var description in list.CategoryDescriptions) {
            string category;
            if (!categories.TryGetValue(description.Key.Trim(), out category) || descriptions.ContainsKey(category))
                throw new IOException("A descrição deve pertencer a uma categoria única da lista.");
            descriptions.Add(category, OptionalDescription(description.Value));
        }
        list.CategoryDescriptions = descriptions;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mod in list.Mods) {
            if (mod == null || !ValidId(mod.Id) || !ids.Add(mod.Id) || mod.Variants == null || mod.Variants.Count == 0 || mod.Variants.Count > 50)
                throw new IOException("A lista contém um mod inválido ou repetido.");
            mod.Name = RequiredText(mod.Name, 300, "Nome do mod");
            mod.Description = OptionalDescription(mod.Description);
            if(!trustRecipes||mod.DetectedPaths==null)mod.DetectedPaths=new List<string>();
            if(mod.DetectedPaths.Count>2000)throw new IOException(GeneralStyle.T(
                "O cadastro de "+mod.Name+" excede o limite de arquivos detectados pelo scanner. Atualize o Loader e execute Verificar (F5).",
                mod.Name+" exceeds the scanner's detected-file limit. Update Loader and run Verify (F5)."));
            foreach(string path in mod.DetectedPaths){
                bool valid=false;
                try{valid=FixedInstaller.InventoryRegistrationPath(path);}catch(IOException){}catch(ArgumentException){}
                if(!valid){
                    string displayed=String.IsNullOrWhiteSpace(path)?GeneralStyle.T("(vazio)","(empty)"):
                        String.Concat(path.Where(value=>!Char.IsControl(value)).Take(240));
                    throw new IOException(GeneralStyle.T(
                        "O cadastro de "+mod.Name+" não foi salvo.\nCaminho recusado pelo scanner: "+displayed+"\nAtualize o Loader e execute Verificar (F5).",
                        mod.Name+" was not saved.\nPath rejected by the scanner: "+displayed+"\nUpdate Loader and run Verify (F5)."));
                }
            }
            mod.DetectedPaths=mod.DetectedPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if(mod.DependencyFile<0||mod.DependencyFile>0&&mod.DependencySource==null)
                throw new IOException("Versão da dependência inválida.");
            if(mod.DependencySource!=null){
                var dependency=GeneralNexusLink.Parse(mod.DependencySource);
                if(dependency==null||dependency.File!=0)throw new IOException("Origem de dependência inválida.");
                mod.DependencySource=dependency.Url;
            }
            mod.CompatibilityGroups = ValidateCompatibilityGroups(mod.CompatibilityGroups);
            if (mod.Tags == null) mod.Tags = new List<string>();
            ValidateTags(mod.Tags);
            if (!String.IsNullOrWhiteSpace(mod.Category)) {
                string category;
                if (!categories.TryGetValue(mod.Category.Trim(), out category)) throw new IOException("Categoria desconhecida em " + mod.Name + ".");
                mod.Category = category;
            } else mod.Category = null;
            var variantIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var variant in mod.Variants) {
                if (variant == null || !ValidId(variant.Id) || !variantIds.Add(variant.Id))
                    throw new IOException("Versão inválida ou repetida em " + mod.Name + ".");
                var natural = variant.NaturalOption;
                if (natural != null && (mod.Id != EbbBody || natural.Id != variant.Id || natural.NaturalOption != null))
                    throw new IOException("Configuração Natural inválida em " + mod.Name + ".");
                foreach (var option in variant.WithNaturalOption()) {
                    ValidateVariant(mod, option, categories);
                    if (!trustRecipes || option == natural) { option.CyberpunkId = null; option.CyberpunkVariant = null; }
                }
            }
            if (String.IsNullOrEmpty(mod.AlternativeGroup)) mod.AlternativeGroup = null;
            else if (!ValidId(mod.AlternativeGroup)) throw new IOException("Associação de alternativas inválida.");
            if (!variantIds.Contains(mod.DefaultVariant)) throw new IOException("Escolha a versão principal de " + mod.Name + ".");
        }
        ValidateFolders(list,ids);
        ValidateAlternativeGroups(list);
        if (list.Presets == null) list.Presets = new List<GeneralModPreset>();
        if (list.Presets.Count > 100) throw new IOException("Use no máximo 100 presets por lista.");
        var presetIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var preset in list.Presets) {
            if (preset == null || !ValidId(preset.Id) || !presetIds.Add(preset.Id) || preset.ModIds == null || preset.ModIds.Count > 1000)
                throw new IOException("A lista contém um preset inválido ou repetido.");
            preset.Name = RequiredText(preset.Name, 300, "Nome do preset");
            if (preset.Categories == null) preset.Categories = new List<string>();
            if (preset.Categories.Count > 1000) throw new IOException("O preset contém categorias demais.");
            var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string category in preset.Categories)
                if (category == null || !list.Categories.Contains(category, StringComparer.OrdinalIgnoreCase) || !groups.Add(category))
                    throw new IOException("O preset contém uma categoria desconhecida ou repetida.");
            var members = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in preset.ModIds)
                if (id == null || !ids.Contains(id) || !members.Add(id)) throw new IOException("O preset contém um mod desconhecido ou repetido.");
        }
        GeneralPresetProfiles.Validate(list,trustRecipes);
    }

    static void ValidateFolders(GeneralModList list,HashSet<string> mods){
        if(list.Folders==null)list.Folders=new List<GeneralModFolder>();
        if(list.Folders.Count>1000)throw new IOException("A lista contém pastas demais.");
        var folderIds=new HashSet<string>(StringComparer.Ordinal);
        var assigned=new HashSet<string>(StringComparer.Ordinal);
        foreach(var folder in list.Folders){
            if(folder==null||!ValidId(folder.Id)||!folderIds.Add(folder.Id)||folder.ModIds==null||folder.ModIds.Count>1000)
                throw new IOException("Pasta de mods inválida ou repetida.");
            folder.Name=RequiredText(folder.Name,120,"Nome da pasta");
            folder.ModIds.RemoveAll(id=>!mods.Contains(id));
            if(folder.ModIds.Any(id=>!assigned.Add(id)))throw new IOException("Um mod pertence a mais de uma pasta.");
        }
        list.Folders.RemoveAll(folder=>folder.ModIds.Count==0);
    }

    static void ValidateTags(List<string> tags) {
        if (tags == null) return;
        if (tags.Count > 32) throw new IOException("Use no máximo 32 tags por mod.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < tags.Count; i++) {
            tags[i] = RequiredText(tags[i], 60, "Tag");
            if (!seen.Add(tags[i])) throw new IOException("O mod contém tags repetidas.");
        }
    }

    static void ValidateVariant(GeneralModEntry mod, GeneralModVariant variant, Dictionary<string, string> categories) {
        GeneralInstallRoutes.Validate(variant.InstallRoutes);
        if (variant.Sources == null || variant.Sources.Count == 0 || variant.Sources.Count > 32)
            throw new IOException("Versão inválida em " + mod.Name + ".");
        variant.Name = RequiredText(variant.Name, 300, "Nome da versão");
        if (variant.DisplayName != null) variant.DisplayName = RequiredText(variant.DisplayName, 300, "Nome do mod");
        if (variant.Description != null) variant.Description = OptionalDescription(variant.Description);
        ValidateTags(variant.Tags);
        if (variant.Category != null) {
            string category = variant.Category.Trim();
            if (category.Length == 0) variant.Category = "";
            else if (categories.TryGetValue(category, out category)) variant.Category = category;
            else throw new IOException("Categoria desconhecida em " + mod.Name + ".");
        }
        variant.OutputFolders=ModOutputIndex.NormalizeFolders(variant.OutputFolders);
        variant.CompatibilityGroups = ValidateCompatibilityGroups(variant.CompatibilityGroups);
        if(variant.RequiredMods==null)variant.RequiredMods=new List<string>();
        if(variant.RequiredMods.Count>32||variant.RequiredMods.Any(id=>!ValidId(id)||id==mod.Id)||
            variant.RequiredMods.Distinct(StringComparer.Ordinal).Count()!=variant.RequiredMods.Count)
            throw new IOException("Vínculos de dependência inválidos em "+mod.Name+".");
        if(variant.References==null)variant.References=new List<string>();
        if(variant.References.Count>32||variant.References.Any(url=>!ValidReference(url)))
            throw new IOException(GeneralStyle.T("Use um link HTTPS válido em cada referência.","Enter a valid HTTPS URL for each reference."));
        variant.References=variant.References.Distinct(StringComparer.Ordinal).ToList();
        if(variant.SourceInfo==null)variant.SourceInfo=new Dictionary<string,GeneralSourceInfo>();
        if(variant.SourceInfo.Count>32||variant.SourceInfo.Any(pair=>!variant.Sources.Contains(pair.Key)||pair.Value==null||pair.Value.Bytes<0||pair.Value.Bytes>128L*1024*1024*1024||String.IsNullOrWhiteSpace(pair.Value.Name)||pair.Value.Name.Length>300||pair.Value.Name.Any(Char.IsControl)||(pair.Value.FileName??"").Length>300||(pair.Value.FileName??"").Any(Char.IsControl)||!ValidSourceVersion(pair.Value.Version)||!ValidSourceVersion(pair.Value.ModVersion)||!GeneralGithubUpdatePackage.ValidSourceInfo(pair.Key,pair.Value)))throw new IOException("Metadados de arquivo inválidos.");
        NormalizeSources(variant);
    }

    static void ValidateChoices(GeneralModState state) {
        state.Theme = String.IsNullOrEmpty(state.Theme) ? "light" : state.Theme;
        state.Language = String.IsNullOrEmpty(state.Language) ? "pt" : state.Language;
        if (state.Theme != "light" && state.Theme != "dark" && state.Theme != "light-red" && state.Theme != "black") throw new IOException("Tema inválido.");
        if (state.Language != "pt" && state.Language != "en") throw new IOException("Idioma inválido.");
        if (!String.IsNullOrEmpty(state.SelectedPreset) && !ValidId(state.SelectedPreset)) throw new IOException("Preset selecionado inválido.");
        GeneralPresetProfiles.EnsureSelection(state);
        if (!state.List.Presets.Any(preset=>preset.Id==state.ReceivedPreset))state.ReceivedPreset=null;
        if (state.ChosenVariants == null) state.ChosenVariants = new Dictionary<string, string>();
        if (state.ResolvedDownloads == null) state.ResolvedDownloads = new Dictionary<string, string>();
        if (state.CyberpunkImports == null) state.CyberpunkImports = new Dictionary<string, string>();
        if (state.SnapshotReceipts == null) state.SnapshotReceipts = new Dictionary<string, string>();
        if(state.SnapshotReceipts.Count>5000||state.SnapshotReceipts.Any(pair=>!Regex.IsMatch(pair.Key??"",@"\A[A-Za-z0-9_-]{1,120}/[A-Za-z0-9_-]{1,120}\z")||!Regex.IsMatch(pair.Value??"",@"\A[a-f0-9]{32}\z")))throw new IOException("Referência de pacote instalado inválida.");
        foreach(var id in state.CyberpunkImports.Values)
            if(id==null||!Regex.IsMatch(id,@"\Afile-[a-f0-9]{64}\z"))throw new IOException("Registro de importação local inválido.");
        foreach(var path in state.ResolvedDownloads.Values)
            if(!GeneralModDownload.IsArchivePath(path))throw new IOException("Referência local de download inválida.");
        var mods = state.List.Mods.ToDictionary(mod => mod.Id, StringComparer.Ordinal);
        state.ManualUpdateMods=(state.ManualUpdateMods??new List<string>()).Where(id=>id!=null&&mods.ContainsKey(id))
            .Distinct(StringComparer.Ordinal).ToList();
        foreach (string id in state.ChosenVariants.Keys.ToArray()) {
            GeneralModEntry mod;
            if (!mods.TryGetValue(id, out mod) || !mod.Variants.Any(variant => variant.Id == state.ChosenVariants[id]))
                state.ChosenVariants.Remove(id);
        }
    }

    static bool ValidSourceVersion(string value){return value==null||(value.Length<=120&&!value.Any(Char.IsControl));}
    static string RequiredText(string value, int maxLength, string label) {
        if (String.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Any(Char.IsControl))
            throw new IOException(label + " inválido ou vazio.");
        return value.Trim();
    }

    static string OptionalDescription(string value) {
        if (value == null) return "";
        if (value.Length > 4000 || value.Any(character => Char.IsControl(character) && character != '\r' && character != '\n' && character != '\t'))
            throw new IOException("Descrição inválida ou maior que 4000 caracteres.");
        return value.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
    }

    static bool ValidId(string id) {
        return id != null && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,120}\z");
    }

    static T Read<T>(string path, params string[] requiredFields){return Read<T>(path,false,requiredFields);}
    static T Read<T>(string path,bool inspection, params string[] requiredFields) {
        Safe.NoLinks(path);
        try {
            using (var stream = new FileStream(path,FileMode.Open,FileAccess.Read,inspection?FileShare.ReadWrite|FileShare.Delete:FileShare.Read)) {
                if (stream.Length > MaxJsonBytes) throw new IOException("A lista excede o limite de 8 MB.");
                using (var reader = new StreamReader(stream)) {
                    string text = reader.ReadToEnd();
                    var fields = Safe.Json.DeserializeObject(text) as Dictionary<string, object>;
                    if (fields == null || !requiredFields.All(fields.ContainsKey)) throw new IOException("Formato de lista inválido.");
                    return Safe.Json.ConvertToType<T>(fields);
                }
            }
        } catch (ArgumentException ex) { throw new IOException("Não foi possível ler a lista de mods.", ex); }
        catch (InvalidOperationException ex) { throw new IOException("Não foi possível ler a lista de mods.", ex); }
    }

    static void Write(string path, object value) {
        if (Encoding.UTF8.GetByteCount(Safe.Json.Serialize(value)) > MaxJsonBytes)
            throw new IOException("A lista excede o limite de 8 MB.");
        Safe.WriteJson(path, value);
    }
}
