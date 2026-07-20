using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Analysis.DI;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Synthesis;
using Mutagen.Bethesda.Synthesis.Settings;
using Noggog;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace SkyRaces
{
    public enum RaceHandlingMode
    {
        Change,      // Set the NPC's race to the template's race (a true race change)
        Pseudocopy,  // Clone the NPC's own race and graft the template's appearance onto it
        Leave        // Keep the NPC's original race untouched
    }

    public class PatcherSettings
    {

        [SynthesisSettingName("Output Folder")]
        [SynthesisTooltip("Folder for facegen output and temp data (e.g., C:\\Skyrim\\Data\\BeastLady). Required.")]
        public string OutputFolder { get; set; } = "   ";

        [SynthesisSettingName("Merge Template Mods into Output")]
        [SynthesisTooltip("If enabled, all records used from the Template Mods are copied into the SkyRaces output, so you can DISABLE the Template Mods afterward to free plugin slots. Note: increases the output plugin's record count.")]
        public bool MergeTemplateMods { get; set; } = false;

        [SynthesisSettingName("Do Not Merge These Mods")]
        [SynthesisTooltip("Mods that will NEVER be absorbed even if referenced by templates (they stay as masters). Base-game masters are always protected. Add shared-resource mods here (e.g., a hair pack used by many other NPCs) that you intend to keep enabled.")]
        public HashSet<ModKey> MergeExclusions { get; set; } = [];

        [SynthesisSettingName("Template Mods")]
        [SynthesisTooltip("Mods providing appearance templates (e.g., KZstyle-ARG.esp, FluffArgonians.esp). Add as many as you like.")]
        public HashSet<ModKey> ReplacerMods { get; set; } = [];

        [SynthesisSettingName("Template Mods Without Facegen")]
        [SynthesisTooltip("Template Mods whose templates have NO loose facegen files. Use for templates whose look comes from the RACE skin or worn armor rather than facegen. Best paired with 'Change' race handling so the target inherits the template race's skin. Do NOT list normal humanoid templates here, or you'll get the gray-face bug. Add a mod to EITHER this list OR 'Template Mods' - not both.")]
        public HashSet<ModKey> NoFacegenTemplateMods { get; set; } = [];

        [SynthesisSettingName("Target Races to Patch")]
        [SynthesisTooltip("Races of NPCs to patch (e.g., ArgonianRace, ArgonianRaceVampire). Enter one or more race EditorIDs.")]
        public HashSet<string> TargetRacesToPatch { get; set; } = [];

        [SynthesisSettingName("Template Races")]
        [SynthesisTooltip("Races of templates in the Replacer Mods (e.g., ArgonianRaceKZ, HybridRace). Enter one or more race EditorIDs.")]
        public HashSet<string> TemplateRaces { get; set; } = [];

        [SynthesisSettingName("Race Handling Mode")]
        [SynthesisTooltip("How to set a patched NPC's race:\n- Change: switch the NPC to the template's race (the NPC gains the template race's stats/abilities). Best for 'become this race' setups.\n- Pseudocopy: create a hybrid race that keeps the NPC's ORIGINAL race stats/keywords/balance but looks like the template. Best for appearance-only changes on balanced modlists.\n- Leave: keep the NPC's original race untouched (only safe when template and original share the same body type).")]
        public RaceHandlingMode RaceHandling { get; set; } = RaceHandlingMode.Change;

        [SynthesisSettingName("Preserve Last Run Appearances")]
        [SynthesisTooltip("If enabled, NPCs will reuse the exact templates assigned to them in the previous run, preventing random reassignment.")]
        public bool PreserveLastRunAppearances { get; set; } = false;

        [SynthesisSettingName("Patch Chance Percentage")]
        [SynthesisTooltip("The percentage chance (0-100) that an eligible NPC will be patched. If 'Preserve Last Run Appearances' is enabled, NPCs that were patched in the previous run will always be patched again, bypassing this chance.")]
        public float PatchChancePercentage { get; set; } = 100f;

        [SynthesisSettingName("Patch Non-Unique NPCs Only")]
        [SynthesisTooltip("If enabled, only NPCs without the IsUnique flag are patched. Great for protecting named characters, merchants, and quest NPCs from getting random faces/races.")]
        public bool PatchNonUniqueOnly { get; set; } = false;

        [SynthesisSettingName("Target Mods to Patch")]
        [SynthesisTooltip("Mods to scan for NPCs to patch. Leave empty to scan the entire load order.")]
        public HashSet<ModKey> TargetModsToPatch { get; set; } = [];

        [SynthesisSettingName("Mods to Exclude from Patching")]
        [SynthesisTooltip("Mods to skip during patching (e.g., mods with custom NPCs to preserve).")]
        public HashSet<ModKey> ModsToExcludeFromPatching { get; set; } = [];

        [SynthesisSettingName("NPCs to Exclude from Patching")]
        [SynthesisTooltip("Specific NPCs to skip patching.")]
        public List<IFormLinkGetter<INpcGetter>> NpcsToExcludeFromPatching { get; set; } = [];

        [SynthesisSettingName("Force ESP Splitting")]
        [SynthesisTooltip("If you encounter 'Too Many Masters' Synthesis error, enable this option to split the final ESP.")]
        public bool ForceEspSplitting { get; set; } = false;

        [SynthesisSettingName("Flag Output Plugins as ESL")]
        [SynthesisTooltip("If enabled, output plugins are flagged as ESL (Light Master) if they have 2048 or fewer new records.")]
        public bool FlagOutputAsEsl { get; set; } = false;
    }

    public class Program
    {
        static Lazy<PatcherSettings> Settings = null!;

        public static async Task<int> Main(string[] args)
        {
            return await SynthesisPipeline.Instance
                .AddPatch<ISkyrimMod, ISkyrimModGetter>(Patch)
                .SetAutogeneratedSettings(
                    nickname: "Settings",
                    path: "settings.json",
                    out Settings)
                .SetTypicalOpen(GameRelease.SkyrimSE, "SkyRaces.esp")
                .Run(args);
        }

        private static void BatchCopyFiles(List<(string SourcePath, string DestPath)> fileCopyOperations)
        {
            if (fileCopyOperations.Count == 0) return;

            var directories = fileCopyOperations
                .Select(op => Path.GetDirectoryName(op.DestPath))
                .Distinct()
                .ToList();

            foreach (var dir in directories)
            {
                if (dir != null)
                {
                    Directory.CreateDirectory(dir);
                }
            }

            foreach (var (sourcePath, destPath) in fileCopyOperations)
            {
                try
                {
                    File.Copy(sourcePath, destPath, true);
                    Console.WriteLine($"Copied file to: {destPath}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to copy file from {sourcePath} to {destPath}: {ex.Message}");
                }
            }
        }

        // Creates a "hybrid" race that keeps the NPC's ORIGINAL race (stats, skills, keywords,
        // abilities - i.e. its balance) but grafts the TEMPLATE race's appearance-relevant
        // fields (eyes, hairs, head data, skeleton, skin, facegen clamps) on top. Results are
        // cached per (original, template) pair so only one race is generated per combination.
        // Returns the original race FormKey unchanged if anything can't be resolved (safe fallback).
        private static FormKey PseudoCopyRace(
            FormKey originalRaceFk,
            FormKey templateRaceFk,
            Dictionary<(FormKey Original, FormKey Template), FormKey> cache,
            IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            if (cache.TryGetValue((originalRaceFk, templateRaceFk), out var cached))
                return cached;

            if (!state.LinkCache.TryResolve<IRaceGetter>(originalRaceFk, out var originalRace) ||
                !state.LinkCache.TryResolve<IRaceGetter>(templateRaceFk, out var templateRace))
            {
                // Can't resolve one of the races - leave the NPC's race unchanged.
                return originalRaceFk;
            }

            // Start as a full clone of the balanced original race (winning override)...
            var newRace = state.PatchMod.Races.AddNew();
            newRace.DeepCopyIn(originalRace);

            // ...with a distinct EditorID so it never collides with the original.
            newRace.EditorID = $"SkyRaces_{originalRace.EditorID ?? originalRaceFk.IDString()}_as_{templateRace.EditorID ?? templateRaceFk.IDString()}";

            // NPC-only race.
            newRace.Flags &= ~Race.Flag.Playable;

            // --- Graft appearance-relevant fields from the template race ---
            if (newRace.Eyes != null && templateRace.Eyes != null)
            {
                newRace.Eyes.Clear();
                newRace.Eyes.AddRange(templateRace.Eyes);
            }

            if (newRace.FaceFxPhonemes != null && templateRace.FaceFxPhonemes != null)
            {
                newRace.FaceFxPhonemes.Clear();
                newRace.FaceFxPhonemes.DeepCopyIn(templateRace.FaceFxPhonemes);
            }

            newRace.FacegenFaceClamp = templateRace.FacegenFaceClamp;
            newRace.FacegenMainClamp = templateRace.FacegenMainClamp;

            if (newRace.Hairs != null && templateRace.Hairs != null)
            {
                newRace.Hairs.Clear();
                newRace.Hairs.AddRange(templateRace.Hairs);
            }

            if (newRace.HeadData != null && templateRace.HeadData != null)
            {
                if (newRace.HeadData.Female != null && templateRace.HeadData.Female != null)
                {
                    newRace.HeadData.Female.Clear();
                    newRace.HeadData.Female.DeepCopyIn(templateRace.HeadData.Female);
                }
                if (newRace.HeadData.Male != null && templateRace.HeadData.Male != null)
                {
                    newRace.HeadData.Male.Clear();
                    newRace.HeadData.Male.DeepCopyIn(templateRace.HeadData.Male);
                }
            }

            if (newRace.MorphRace != null && templateRace.MorphRace != null)
            {
                newRace.MorphRace.SetTo(templateRace.MorphRace);
            }

            if (newRace.SkeletalModel != null && templateRace.SkeletalModel != null)
            {
                if (newRace.SkeletalModel.Female != null && templateRace.SkeletalModel.Female != null)
                {
                    newRace.SkeletalModel.Female.Clear();
                    newRace.SkeletalModel.Female.DeepCopyIn(templateRace.SkeletalModel.Female);
                }
                if (newRace.SkeletalModel.Male != null && templateRace.SkeletalModel.Male != null)
                {
                    newRace.SkeletalModel.Male.Clear();
                    newRace.SkeletalModel.Male.DeepCopyIn(templateRace.SkeletalModel.Male);
                }
            }

            if (newRace.Skin != null && templateRace.Skin != null)
            {
                newRace.Skin.SetTo(templateRace.Skin);
            }

            // Cache before patching armor addons.
            cache[(originalRaceFk, templateRaceFk)] = newRace.FormKey;

            // Register the new race ONLY on the armatures of its naked body (the Skin armor we
            // grafted from the template race). Do NOT scan the whole load order adding the race
            // to every armor that supports the original/template race - on a big modlist that is
            // hundreds of multi-mod ARMAs, which explodes the master count AND drags their
            // template-race references into the patch (the source of the dangling links). The
            // base body is what needs the race to avoid neck seams.
            var newRaceLink = new FormLink<IRaceGetter>(newRace.FormKey);
            var bodyArmors = new HashSet<FormKey>();
            if (!newRace.Skin.IsNull) bodyArmors.Add(newRace.Skin.FormKey);

            foreach (var armorFk in bodyArmors)
            {
                if (!state.LinkCache.TryResolve<IArmorGetter>(armorFk, out var armor)) continue;
                foreach (var aa in armor.Armature)
                {
                    if (aa.IsNull) continue;
                    if (!state.LinkCache.TryResolve<IArmorAddonGetter>(aa.FormKey, out var arma)) continue;

                    var moddedArma = state.PatchMod.ArmorAddons.GetOrAddAsOverride(arma);
                    if (!moddedArma.AdditionalRaces.Any(r => r.FormKey == newRace.FormKey))
                        moddedArma.AdditionalRaces.Add(newRaceLink);
                }
            }

            Console.WriteLine($"Pseudocopied race '{originalRace.EditorID}' -> '{newRace.EditorID}' (appearance from '{templateRace.EditorID}')");
            return newRace.FormKey;
        }

        public static void Patch(IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            var settings = Settings.Value;
            Console.WriteLine("SkyRaces patcher running...");

            // Validate output folder
            if (string.IsNullOrEmpty(settings.OutputFolder))
            {
                throw new Exception("Output Folder is not specified. Please specify a folder for facegen output.");
            }

            if (Path.GetFullPath(settings.OutputFolder).Equals(Path.GetFullPath(state.DataFolderPath), StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception("Output Folder cannot be the game's Data folder. This would permanently overwrite original facegen files. Please use a separate mod folder.");
            }

            // Build the combined set of template mods to scan (facegen-required + no-facegen).
            var allTemplateMods = new HashSet<ModKey>(settings.ReplacerMods ?? []);
            allTemplateMods.UnionWith(settings.NoFacegenTemplateMods ?? []);

            // Validate Template Mods
            if (!allTemplateMods.Any())
            {
                throw new Exception("No Template Mods specified. Add at least one mod to 'Template Mods' or 'Template Mods Without Facegen'.");
            }
            var missingMods = allTemplateMods.Where(m => !state.LoadOrder.ContainsKey(m)).ToList();
            if (missingMods.Any())
            {
                throw new Exception($"The following Template Mods are not found in the load order: {string.Join(", ", missingMods.Select(m => m.FileName))}");
            }

            // Validate Target Races
            if (!settings.TargetRacesToPatch.Any())
            {
                throw new Exception("No races specified in 'Target Races to Patch'. At least one race EditorID is required.");
            }

            // Validate Template Races
            if (settings.TemplateRaces == null || !settings.TemplateRaces.Any())
            {
                throw new Exception("No Template Races specified. At least one race EditorID is required.");
            }

            // Validate race EditorIDs against load order
            var validRaceEditorIDs = state.LoadOrder.PriorityOrder.Race().WinningOverrides()
                .Select(race => race.EditorID)
                .Where(id => !string.IsNullOrEmpty(id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var invalidTargetRaces = settings.TargetRacesToPatch.Where(r => !validRaceEditorIDs.Contains(r)).ToList();
            if (invalidTargetRaces.Any())
            {
                throw new Exception($"Invalid race EditorIDs in 'Target Races to Patch': {string.Join(", ", invalidTargetRaces)}. Check your load order.");
            }

            var invalidTemplateRaces = settings.TemplateRaces.Where(r => !validRaceEditorIDs.Contains(r)).ToList();
            if (invalidTemplateRaces.Any())
            {
                throw new Exception($"Invalid race EditorIDs in 'Template Races': {string.Join(", ", invalidTemplateRaces)}. Check your load order.");
            }

            // Set output folder
            string outputFolder = settings.OutputFolder;
            Directory.CreateDirectory(outputFolder);
            Console.WriteLine($"Using output folder: {outputFolder}");
            Console.WriteLine("Note: Facegen files must be loose (not in BSAs). Extract BSAs from the replacer mods if needed.");

            // Define path for temp templates JSON
            var espBaseName = Path.GetFileNameWithoutExtension(state.PatchMod.ModKey.FileName);
            var tempTemplatesPath = Path.Combine(outputFolder, $"{espBaseName}TempTemplates.json");

            // Load temporary templates from previous run
            Dictionary<string, string> tempTemplates = [];
            if (File.Exists(tempTemplatesPath))
            {
                try
                {
                    var json = File.ReadAllText(tempTemplatesPath);
                    tempTemplates = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
                    Console.WriteLine($"Loaded {tempTemplates.Count} preserved templates from previous run.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error loading {tempTemplatesPath}: {ex.Message}. Starting with an empty temp cache.");
                }
            }

            // Define parts to copy
            var partsToCopy = new HashSet<string>
            {
                "PNAM", "HEDP", "WNAM", "QNAM", "NAM9", "NAMA", "Tint Layers", "FTST", "HCLF", "NAM7", "NAM6"
            };

            // Initialize data structures
            var templatesByGender = new Dictionary<bool, List<INpcGetter>> { { true, new List<INpcGetter>() }, { false, new List<INpcGetter>() } };
            var skippedTemplates = new Dictionary<string, string>();
            var filterReasons = new Dictionary<string, int>();
            var fileCopyOperations = new List<(string SourcePath, string DestPath)>();
            var appearanceSeeds = new HashSet<FormKey>();
            // Cache of pseudocopied races, keyed by (original race, template race) so identical
            // race pairs reuse one generated race instead of creating duplicates.
            var pseudoCopiedRaces = new Dictionary<(FormKey Original, FormKey Template), FormKey>();
            var random = new Random();
            int successfulPatches = 0;

            // Cache facegen file existence
            Console.WriteLine("Caching facegen file existence...");
            var facegenCache = new Dictionary<(string ModKey, string FormID), (bool NifExists, bool DdsExists)>();
            foreach (var npc in state.LoadOrder.PriorityOrder.WinningOverrides<INpcGetter>())
            {
                var race = npc.Race.TryResolve(state.LinkCache)?.EditorID;
                if (race != null && (settings.TargetRacesToPatch.Contains(race) || settings.TemplateRaces.Contains(race)))
                {
                    var modKey = npc.FormKey.ModKey.FileName.ToString();
                    var formId = npc.FormKey.IDString();
                    var nifPath = Path.Combine(state.DataFolderPath, "meshes", "actors", "character", "facegendata", "facegeom", modKey, $"00{formId}.nif");
                    var ddsPath = Path.Combine(state.DataFolderPath, "textures", "actors", "character", "facegendata", "facetint", modKey, $"00{formId}.dds");
                    facegenCache[(modKey, formId)] = (File.Exists(nifPath), File.Exists(ddsPath));
                }
            }
            Console.WriteLine($"Cached facegen existence for {facegenCache.Count} NPCs.");

            // Cache NPC overrides
            Console.WriteLine("Building NPC override cache...");
            var overrideCache = state.LoadOrder.PriorityOrder.WinningOverrides<INpcGetter>()
                .ToDictionary(n => n.FormKey, n => n);

            // Collect templates from ALL specified replacer mods (both lists combined)
            Console.WriteLine($"\nCollecting templates from {allTemplateMods.Count} mod(s) for races: {string.Join(", ", settings.TemplateRaces)}...");
            foreach (var replacerModKey in allTemplateMods)
            {
                var mod = state.LoadOrder[replacerModKey].Mod;
                if (mod == null) continue;

                foreach (var npc in mod.Npcs)
                {
                    var race = npc.Race.TryResolve(state.LinkCache)?.EditorID;
                    if (race != null && settings.TemplateRaces.Contains(race))
                    {
                        var isFemale = npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Female);
                        var (nifExists, ddsExists) = facegenCache[(npc.FormKey.ModKey.FileName.ToString(), npc.FormKey.IDString())];
                        if (nifExists && ddsExists)
                        {
                            templatesByGender[isFemale].Add(npc);
                        }
                        else if (settings.NoFacegenTemplateMods.Contains(replacerModKey))
                        {
                            // This template mod is flagged as "no facegen needed" (templates whose look comes from the race skin / worn armor).
                            // Add it to the pool anyway; the facegen copy step below is guarded so it simply copies
                            // whatever files happen to exist (possibly none).
                            templatesByGender[isFemale].Add(npc);
                            Console.WriteLine($"[No-Facegen Template] Added {npc.EditorID ?? "Unnamed"} ({npc.FormKey}) from {replacerModKey.FileName} despite missing facegen (.nif: {nifExists}, .dds: {ddsExists}). Appearance relies on race skin / worn armor.");
                        }
                        else
                        {
                            skippedTemplates[npc.FormKey.ToString()] = $"Missing loose facegen files (.nif: {nifExists}, .dds: {ddsExists}) in mod {replacerModKey.FileName}";
                        }
                    }
                }
            }

            Console.WriteLine($"Found {templatesByGender[false].Count} male and {templatesByGender[true].Count} female templates across all specified template mods and races.");

            // Create a HashSet of valid template FormKeys for quick and safe lookup during preservation check
            var validTemplateFormKeys = new HashSet<FormKey>();
            validTemplateFormKeys.UnionWith(templatesByGender[true].Select(t => t.FormKey));
            validTemplateFormKeys.UnionWith(templatesByGender[false].Select(t => t.FormKey));

            // Initialize dictionary to track current run assignments
            var currentRunTemplates = new Dictionary<string, string>();

            // Patch NPCs
            var patchedNpcs = new HashSet<FormKey>();
            bool patchEntireLoadOrder = !settings.TargetModsToPatch.Any();

            foreach (var npc in state.LoadOrder.PriorityOrder.WinningOverrides<INpcGetter>())
            {
                if (patchedNpcs.Contains(npc.FormKey))
                    continue;

                var race = npc.Race.TryResolve(state.LinkCache)?.EditorID;
                var isFemale = npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Female);
                var isPlayer = npc.EditorID?.Equals("Player", StringComparison.OrdinalIgnoreCase) ?? false;
                var isPreset = npc.EditorID?.ToLowerInvariant().Contains("preset") ?? false;

                if (race == null || !settings.TargetRacesToPatch.Contains(race))
                {
                    filterReasons["Invalid Race"] = filterReasons.GetValueOrDefault("Invalid Race", 0) + 1;
                    continue;
                }
                if (isPlayer || isPreset)
                {
                    filterReasons[isPlayer ? "Player" : "Preset"] = filterReasons.GetValueOrDefault(isPlayer ? "Player" : "Preset", 0) + 1;
                    continue;
                }

                // PATCH NON-UNIQUE ONLY
                if (settings.PatchNonUniqueOnly && npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Unique))
                {
                    filterReasons["Unique NPC"] = filterReasons.GetValueOrDefault("Unique NPC", 0) + 1;
                    continue;
                }

                if (!patchEntireLoadOrder && !settings.TargetModsToPatch.Contains(npc.FormKey.ModKey))
                {
                    filterReasons["Not in Target Mods"] = filterReasons.GetValueOrDefault("Not in Target Mods", 0) + 1;
                    continue;
                }

                if (settings.ModsToExcludeFromPatching.Contains(npc.FormKey.ModKey) ||
                    settings.NpcsToExcludeFromPatching.Any(ex => ex.FormKey == npc.FormKey))
                {
                    filterReasons["Excluded Mod/NPC"] = filterReasons.GetValueOrDefault("Excluded Mod/NPC", 0) + 1;
                    continue;
                }

                var templates = templatesByGender[isFemale];
                if (templates == null || !templates.Any())
                {
                    Console.WriteLine($"No {(isFemale ? "female" : "male")} templates found for any specified template race for NPC {npc.EditorID ?? "Unnamed"} ({npc.FormKey}). Skipping.");
                    continue;
                }

                INpcGetter template = null;
                bool usePreserved = false;

                // Check if we should preserve the last run's template for this NPC
                if (settings.PreserveLastRunAppearances && tempTemplates.TryGetValue(npc.FormKey.ToString(), out var savedTemplateKey))
                {
                    if (FormKey.TryFactory(savedTemplateKey, out var savedFormKey) &&
                        state.LinkCache.TryResolve<INpcGetter>(savedFormKey, out var preservedTemplate))
                    {
                        var preservedIsFemale = preservedTemplate.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Female);

                        // Verify if the preserved template is still valid (matches gender and is in our collected pool)
                        if (preservedIsFemale == isFemale && validTemplateFormKeys.Contains(preservedTemplate.FormKey))
                        {
                            template = preservedTemplate;
                            usePreserved = true;
                            Console.WriteLine($"[Preserved] Reusing template for {npc.EditorID ?? "Unnamed"}: {template.EditorID ?? "Unnamed"} ({template.FormKey})");
                        }
                    }
                }

                if (!usePreserved)
                {
                    // Roll against the patch chance; NPCs that fail keep their original race
                    if (settings.PatchChancePercentage < 100f)
                    {
                        double roll = random.NextDouble() * 100.0;
                        if (roll >= settings.PatchChancePercentage)
                        {
                            filterReasons["Failed Patch Chance Roll"] = filterReasons.GetValueOrDefault("Failed Patch Chance Roll", 0) + 1;
                            Console.WriteLine($"[Skipped - Failed Chance Roll] {npc.EditorID ?? "Unnamed"} ({npc.FormKey}) rolled {roll:F1}% (Threshold: {settings.PatchChancePercentage}%). Remaining original race.");
                            continue;
                        }
                    }

                    // Pick a random template from the combined pool
                    template = templates[random.Next(templates.Count)];
                }

                // Safety: skip if no template ended up selected
                if (template == null)
                {
                    continue;
                }

                // Patch NPC
                var patchedNpc = state.PatchMod.Npcs.GetOrAddAsOverride(npc);
                if (patchedNpc == null)
                {
                    Console.WriteLine($"Failed to create patched NPC for {npc.EditorID ?? "Unnamed"} ({npc.FormKey})");
                    continue;
                }

                // Forward winning override records
                if (overrideCache.TryGetValue(npc.FormKey, out var cachedOverride))
                {
                    patchedNpc.Configuration = cachedOverride.Configuration.DeepCopy();
                    patchedNpc.Keywords = (cachedOverride.Keywords ?? []).ToExtendedList();
                    if (patchedNpc.Items != null && cachedOverride.Items != null)
                    {
                        patchedNpc.Items.Clear();
                        patchedNpc.Items.AddRange(cachedOverride.Items.Select(i => i.DeepCopy()));
                    }
                    patchedNpc.Packages.Clear();
                    patchedNpc.Packages.AddRange(cachedOverride.Packages);
                    if (patchedNpc.Perks != null && cachedOverride.Perks != null)
                    {
                        patchedNpc.Perks.Clear();
                        patchedNpc.Perks.AddRange(cachedOverride.Perks.Select(p => p.DeepCopy()));
                    }
                    patchedNpc.Factions.Clear();
                    if (cachedOverride.Factions != null)
                        patchedNpc.Factions.AddRange(cachedOverride.Factions.Select(f => f.DeepCopy()));
                }

                // Copy appearance records
                if (partsToCopy.Contains("PNAM") && template.HeadParts != null) patchedNpc.HeadParts.SetTo(template.HeadParts);
                if (partsToCopy.Contains("HEDP")) patchedNpc.Height = template.Height != 0.0f ? template.Height : 1.0f;
                if (partsToCopy.Contains("WNAM") && template.WornArmor != null) patchedNpc.WornArmor.SetTo(template.WornArmor);
                if (partsToCopy.Contains("QNAM")) patchedNpc.TextureLighting = template.TextureLighting;
                if (partsToCopy.Contains("NAM9") && template.FaceMorph != null) patchedNpc.FaceMorph = template.FaceMorph.DeepCopy();
                if (partsToCopy.Contains("NAMA") && template.FaceParts != null) patchedNpc.FaceParts = template.FaceParts.DeepCopy();
                if (partsToCopy.Contains("Tint Layers") && template.TintLayers != null)
                    patchedNpc.TintLayers.SetTo(template.TintLayers.Select(t => t.DeepCopy()));
                if (partsToCopy.Contains("FTST") && template.HeadTexture != null) patchedNpc.HeadTexture.SetTo(template.HeadTexture);
                if (partsToCopy.Contains("HCLF") && template.HairColor != null) patchedNpc.HairColor.SetTo(template.HairColor);
                if (partsToCopy.Contains("NAM7")) patchedNpc.Weight = template.Weight != 0.0f ? template.Weight : 50.0f;
                if (partsToCopy.Contains("NAM6"))
                {
                    switch (settings.RaceHandling)
                    {
                        case RaceHandlingMode.Change:
                            // True race change: NPC becomes the template's race.
                            patchedNpc.Race.SetTo(template.Race);
                            break;

                        case RaceHandlingMode.Pseudocopy:
                            // Keep the NPC's original (balanced) race stats, but graft the
                            // template's appearance onto a generated hybrid race. patchedNpc.Race
                            // is still the ORIGINAL race at this point.
                            var originalRaceFk = patchedNpc.Race.FormKey;
                            var pseudoRaceFk = PseudoCopyRace(originalRaceFk, template.Race.FormKey, pseudoCopiedRaces, state);
                            patchedNpc.Race.SetTo(pseudoRaceFk);

                            // Register the pseudocopy race on the donor's WornArmor armatures too.
                            // PseudoCopyRace only registers the race's naked Skin; donors whose look
                            // comes from a custom body (e.g. D7_Chie_Body) would otherwise be invisible
                            // because that armor's addons don't list the generated race.
                            if (!template.WornArmor.IsNull &&
                                state.LinkCache.TryResolve<IArmorGetter>(template.WornArmor.FormKey, out var pseudoWornArmor))
                            {
                                var pseudoRaceLink = new FormLink<IRaceGetter>(pseudoRaceFk);
                                foreach (var aa in pseudoWornArmor.Armature)
                                {
                                    if (aa.IsNull) continue;
                                    if (!state.LinkCache.TryResolve<IArmorAddonGetter>(aa.FormKey, out var arma)) continue;
                                    var moddedArma = state.PatchMod.ArmorAddons.GetOrAddAsOverride(arma);
                                    if (!moddedArma.AdditionalRaces.Any(r => r.FormKey == pseudoRaceFk))
                                        moddedArma.AdditionalRaces.Add(pseudoRaceLink);
                                }
                            }
                            break;

                        case RaceHandlingMode.Leave:
                            // Keep the NPC's original race exactly as-is.
                            break;
                    }
                }

                // Collect appearance links as seeds for dependency-chain merging
                if (settings.MergeTemplateMods)
                {
                    if (!template.Race.IsNull) appearanceSeeds.Add(template.Race.FormKey);
                    foreach (var hp in template.HeadParts)
                        if (!hp.IsNull) appearanceSeeds.Add(hp.FormKey);
                    if (!template.WornArmor.IsNull) appearanceSeeds.Add(template.WornArmor.FormKey);
                    if (!template.HeadTexture.IsNull) appearanceSeeds.Add(template.HeadTexture.FormKey);
                    if (!template.HairColor.IsNull) appearanceSeeds.Add(template.HairColor.FormKey);
                }

                // Copy facegen files
                var npcFid = npc.FormKey.IDString();
                var templateFid = template.FormKey.IDString();
                var templateModKey = template.FormKey.ModKey.FileName.ToString();
                var npcModKey = npc.FormKey.ModKey.FileName.ToString();

                var templateNif = Path.Combine(state.DataFolderPath, "meshes", "actors", "character", "facegendata", "facegeom", templateModKey, $"00{templateFid}.nif");
                var templateDds = Path.Combine(state.DataFolderPath, "textures", "actors", "character", "facegendata", "facetint", templateModKey, $"00{templateFid}.dds");
                var patchedNif = Path.Combine(outputFolder, "meshes", "actors", "character", "facegendata", "facegeom", npcModKey, $"00{npcFid}.nif");
                var patchedDds = Path.Combine(outputFolder, "textures", "actors", "character", "facegendata", "facetint", npcModKey, $"00{npcFid}.dds");

                // Only queue facegen files that actually exist. Templates from "Template Mods
                // Without Facegen" may have no .nif/.dds; their look comes from the race skin /
                // worn armor instead, so there's nothing to copy here.
                if (File.Exists(templateNif))
                    fileCopyOperations.Add((templateNif, patchedNif));
                else
                    Console.WriteLine($"[No-Facegen] Skipping .nif copy for {npc.EditorID ?? "Unnamed"} ({npc.FormKey}) - template {template.FormKey} has no facegen mesh.");

                if (File.Exists(templateDds))
                    fileCopyOperations.Add((templateDds, patchedDds));
                else
                    Console.WriteLine($"[No-Facegen] Skipping .dds copy for {npc.EditorID ?? "Unnamed"} ({npc.FormKey}) - template {template.FormKey} has no facetint texture.");

                successfulPatches++;
                patchedNpcs.Add(npc.FormKey);

                // Record the assignment for the next run
                currentRunTemplates[npc.FormKey.ToString()] = template.FormKey.ToString();

                Console.WriteLine($"Patched: {npc.EditorID ?? "Unnamed"} ({npc.FormKey}) using {template.EditorID ?? "Unknown"} ({template.FormKey}) from {templateModKey}");
            }

            // Perform batch file copy
            if (fileCopyOperations.Count > 0)
            {
                Console.WriteLine($"\nPerforming batch file copy for {fileCopyOperations.Count} files...");
                BatchCopyFiles(fileCopyOperations);
            }

            // Save current run templates to JSON
            if (currentRunTemplates.Any())
            {
                try
                {
                    var json = JsonSerializer.Serialize(currentRunTemplates, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(tempTemplatesPath, json);
                    Console.WriteLine($"Saved {currentRunTemplates.Count} template assignments to {tempTemplatesPath}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error saving {tempTemplatesPath}: {ex.Message}");
                }
            }

            // Log summaries
            if (skippedTemplates.Count > 0)
            {
                Console.WriteLine("\n--- SKIPPED TEMPLATES (Not added to pool) ---");
                foreach (var (templateId, reason) in skippedTemplates)
                {
                    Console.WriteLine($"- Template: {templateId}, Reason: {reason}");
                }
                Console.WriteLine("-----------------------------------------------\n");
            }

            if (filterReasons.Count > 0)
            {
                Console.WriteLine("\nFiltered NPCs Summary:");
                foreach (var (reason, count) in filterReasons)
                {
                    Console.WriteLine($"- {reason}: {count}");
                }
            }

            Console.WriteLine($"\nSuccessfully patched {successfulPatches} NPCs with randomized templates from the combined pool.");

            // Merge the entire template dependency chain into the output so template mods
            // AND their dependencies can be disabled afterward.
            if (settings.MergeTemplateMods)
            {
                Console.WriteLine("\n--- Merging template dependency chain into output ---");

                // Mods we must never absorb (kept as masters)
                var protectedMods = new HashSet<ModKey>
    {
        ModKey.FromNameAndExtension("Skyrim.esm"),
        ModKey.FromNameAndExtension("Update.esm"),
        ModKey.FromNameAndExtension("Dawnguard.esm"),
        ModKey.FromNameAndExtension("HearthFires.esm"),
        ModKey.FromNameAndExtension("Dragonborn.esm"),
    };
                protectedMods.UnionWith(settings.MergeExclusions);

                // Walk the reference graph from the copied appearance links
                var modsToAbsorb = new HashSet<ModKey>();
                var visited = new HashSet<FormKey>();
                var toProcess = new Queue<FormKey>(appearanceSeeds);

                while (toProcess.Count > 0)
                {
                    var fk = toProcess.Dequeue();
                    if (fk.IsNull || !visited.Add(fk)) continue;

                    var mk = fk.ModKey;
                    if (mk == state.PatchMod.ModKey || protectedMods.Contains(mk)) continue;

                    modsToAbsorb.Add(mk);

                    if (state.LinkCache.TryResolve<IMajorRecordGetter>(fk, out var rec))
                    {
                        foreach (var link in rec.EnumerateFormLinks())
                        {
                            if (!link.IsNull) toProcess.Enqueue(link.FormKey);
                        }
                    }
                }

                if (modsToAbsorb.Count == 0)
                {
                    Console.WriteLine("No external template dependencies found to merge.");
                }
                else
                {
                    Console.WriteLine($"Found {modsToAbsorb.Count} mod(s) in the dependency chain:");
                    foreach (var mk in modsToAbsorb) Console.WriteLine($"  - {mk.FileName}");

                    // Local helper to clean up Mutagen's type names for logging
                    static string RecType(IMajorRecordGetter r) =>
                        r.GetType().Name.Replace("BinaryOverlay", "").Replace("Getter", "");

                    // Absorb, then remap, then repeat until nothing changes. Each remap can
                    // free up a record that a previous absorb pass had to skip (its
                    // collision-causing sibling is now redirected away), so the next absorb
                    // pass can safely copy it. Looping drives the whole chain down to zero.
                    int maxOuter = modsToAbsorb.Count + 5;
                    for (int outer = 0; outer < maxOuter; outer++)
                    {
                        bool changedThisOuter = false;

                        // --- Absorb pass -------------------------------------------------
                        // Revisit mods across rounds, but NEVER re-copy a record that already
                        // exists in the patch (detected via EditorID) - that caused corruption.
                        int maxRounds = modsToAbsorb.Count + 5;
                        bool progress = true;
                        for (int round = 0; round < maxRounds && progress; round++)
                        {
                            progress = false;

                            // EditorIDs of records we've already copied into the patch
                            var patchOwnedEids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var rec in state.PatchMod.EnumerateMajorRecords())
                                if (rec.FormKey.ModKey.Equals(state.PatchMod.ModKey) && rec.EditorID != null)
                                    patchOwnedEids.Add(rec.EditorID);

                            // Which chain mods are still referenced, and by which target records
                            var referencedByMod = new Dictionary<ModKey, HashSet<FormKey>>();
                            foreach (var rec in state.PatchMod.EnumerateMajorRecords())
                                foreach (var link in rec.EnumerateFormLinks())
                                {
                                    if (link.IsNull) continue;
                                    var mk = link.FormKey.ModKey;
                                    if (!modsToAbsorb.Contains(mk)) continue;
                                    if (!referencedByMod.TryGetValue(mk, out var set))
                                    {
                                        set = new HashSet<FormKey>();
                                        referencedByMod[mk] = set;
                                    }
                                    set.Add(link.FormKey);
                                }

                            if (referencedByMod.Count == 0) break;

                            foreach (var (mk, refs) in referencedByMod)
                            {
                                // Skip if re-absorbing would re-copy an already-copied record
                                // (would collide on a duplicate EditorID and corrupt output).
                                bool wouldCollide = false;
                                foreach (var fk in refs)
                                {
                                    if (state.LinkCache.TryResolve<IMajorRecordGetter>(fk, out var r)
                                        && r.EditorID != null && patchOwnedEids.Contains(r.EditorID))
                                    {
                                        wouldCollide = true;
                                        break;
                                    }
                                }
                                if (wouldCollide) continue;

                                Console.WriteLine($"Absorbing {mk.FileName}...");
                                try
                                {
                                    state.PatchMod.DuplicateFromOnlyReferenced(state.LinkCache, mk, out var _);
                                    progress = true;
                                    changedThisOuter = true;
                                }
                                catch (Exception ex)
                                {
                                    Console.WriteLine($"  Note: {mk.FileName}: {ex.Message}");
                                }
                            }
                        }

                        // --- Remap pass --------------------------------------------------
                        // Some records copied in LATER still point at the ORIGINAL chain
                        // record even though a COPY already exists (matched by type + EditorID).
                        // Redirect those references onto the existing copies.
                        var copyByKey = new Dictionary<(string Type, string Eid), FormKey>();
                        foreach (var rec in state.PatchMod.EnumerateMajorRecords())
                        {
                            if (!rec.FormKey.ModKey.Equals(state.PatchMod.ModKey)) continue;
                            if (rec.EditorID == null) continue;
                            copyByKey[(RecType(rec), rec.EditorID)] = rec.FormKey;
                        }

                        var remap = new Dictionary<FormKey, FormKey>();
                        foreach (var rec in state.PatchMod.EnumerateMajorRecords())
                            foreach (var link in rec.EnumerateFormLinks())
                            {
                                if (link.IsNull) continue;
                                if (!modsToAbsorb.Contains(link.FormKey.ModKey)) continue;
                                if (remap.ContainsKey(link.FormKey)) continue;
                                if (state.LinkCache.TryResolve<IMajorRecordGetter>(link.FormKey, out var orig)
                                    && orig.EditorID != null
                                    && copyByKey.TryGetValue((RecType(orig), orig.EditorID), out var copyFk))
                                {
                                    remap[link.FormKey] = copyFk;
                                }
                            }

                        if (remap.Count > 0)
                        {
                            Console.WriteLine($"Remapping {remap.Count} dangling reference(s) onto existing in-patch copies...");
                            state.PatchMod.RemapLinks(remap);
                            changedThisOuter = true;
                        }

                        // Nothing was absorbed or remapped this round - we're done.
                        if (!changedThisOuter) break;
                    }

                    // Final honesty check: pinpoint exactly what still references the chain mods
                    // Group lingering references by the target record they point at
                    var lingeringByMod = new Dictionary<ModKey, Dictionary<FormKey, (int Count, string Example)>>();
                    foreach (var rec in state.PatchMod.EnumerateMajorRecords())
                    {
                        foreach (var link in rec.EnumerateFormLinks())
                        {
                            if (link.IsNull) continue;
                            var targetMk = link.FormKey.ModKey;
                            if (!modsToAbsorb.Contains(targetMk)) continue;

                            if (!lingeringByMod.TryGetValue(targetMk, out var targets))
                            {
                                targets = new Dictionary<FormKey, (int, string)>();
                                lingeringByMod[targetMk] = targets;
                            }

                            var referrer = $"{rec.EditorID ?? "(no EditorID)"} [{RecType(rec)}:{rec.FormKey.IDString()}]";
                            if (!targets.TryGetValue(link.FormKey, out var entry))
                                entry = (0, referrer);
                            entry.Count++;
                            targets[link.FormKey] = entry;
                        }
                    }

                    if (lingeringByMod.Count == 0)
                    {
                        Console.WriteLine("All template-chain mods fully absorbed - safe to disable them.");
                    }
                    else
                    {
                        Console.WriteLine("WARNING: These mods are STILL referenced and must remain ENABLED:");
                        foreach (var (mk, targets) in lingeringByMod)
                        {
                            Console.WriteLine($"\n  {mk.FileName} - {targets.Count} record(s) still referenced:");
                            int shown = 0;
                            foreach (var (targetFk, info) in targets)
                            {
                                if (shown++ >= 20)
                                {
                                    Console.WriteLine($"    ... and {targets.Count - 20} more record(s).");
                                    break;
                                }

                                // Describe the target record itself
                                string targetDesc = targetFk.ToString();
                                if (state.LinkCache.TryResolve<IMajorRecordGetter>(targetFk, out var target))
                                    targetDesc = $"{target.EditorID ?? "(no EditorID)"} [{RecType(target)}:{targetFk.IDString()}]";

                                Console.WriteLine($"    {targetDesc}  <--  referenced by {info.Count} record(s), e.g. {info.Example}");
                            }
                        }
                        Console.WriteLine("\nWhy: no copy of these records exists in the patch to redirect onto, so the");
                        Console.WriteLine("references can't be dissolved (typically a tight circular reference). Add the");
                        Console.WriteLine("listed mod to 'Do Not Merge These Mods' and keep it enabled.");
                    }

                    Console.WriteLine("--- Merge complete. Template mods and their dependencies can now be disabled. ---\n");
                }
            }

            // Delete previous split ESP files to avoid stale files in load order
            try
            {
                var splitEspBaseName = state.PatchMod.ModKey.FileName.ToString().Replace(".esp", "");
                foreach (var file in Directory.GetFiles(state.DataFolderPath, $"{splitEspBaseName}*.esp"))
                {
                    if (Regex.IsMatch(Path.GetFileName(file), $@"^{splitEspBaseName}_[0-9]+.esp$"))
                    {
                        File.Delete(file);
                        Console.WriteLine($"Deleted previous split ESP: {file}");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Warning: Failed to delete previous split ESP files: {ex.Message}. Continuing with patching.");
            }

            // Add a small delay to ensure file handles are released before Synthesis writes the output
            Thread.Sleep(2000);

            // Check if splitting is needed based on settings or master count
            if (Settings.Value.ForceEspSplitting)
            {
                Console.WriteLine("Force ESP Splitting enabled. Splitting output ESP...");
                var splitter = new MultiModFileSplitter();
                var splitMods = splitter.Split<ISkyrimMod, ISkyrimModGetter>(state.PatchMod, 250).ToList();
                Console.WriteLine($"Split into {splitMods.Count} mods:");

                foreach (var mod in splitMods)
                {
                    mod.MasterReferences.Clear();
                    mod.MasterReferences.AddRange(state.PatchMod.MasterReferences.Select(m => m.DeepCopy()));
                }

                if (settings.FlagOutputAsEsl)
                {
                    foreach (var mod in splitMods)
                    {
                        bool canBeEsl = true;
                        uint newRecordCount = 0;

                        foreach (var rec in mod.EnumerateMajorRecords())
                        {
                            if (rec.FormKey.ModKey.Equals(mod.ModKey))
                            {
                                newRecordCount++;
                                if (rec.FormKey.ID < 0x800 || rec.FormKey.ID > 0xFFF)
                                {
                                    canBeEsl = false;
                                    Console.WriteLine($"Cannot flag split ESP as ESL: New record {rec.FormKey} has FormID outside ESL range (0x800 to 0xFFF).");
                                    break;
                                }
                            }
                        }

                        if (newRecordCount > 2048)
                        {
                            canBeEsl = false;
                            Console.WriteLine($"Cannot flag split ESP as ESL: Exceeds 2048 new records (found {newRecordCount}).");
                        }

                        if (canBeEsl)
                        {
                            mod.ModHeader.Flags |= SkyrimModHeader.HeaderFlag.Small;
                            Console.WriteLine($"Flagged split ESP as ESL.");
                        }
                    }
                }

                for (int i = 0; i < splitMods.Count; i++)
                {
                    var mod = splitMods[i];
                    string outputFileName = i == 0
                        ? state.PatchMod.ModKey.FileName.ToString()
                        : $"{state.PatchMod.ModKey.FileName.ToString().Replace(".esp", "")}_{i + 1}.esp";
                    Console.WriteLine($"Using Synthesis naming: {outputFileName}");

                    var recordCount = mod.EnumerateMajorRecords().Count();
                    Console.WriteLine($"Mod {i}: {outputFileName}, Records: {recordCount}");

                    mod.WriteToBinary(
                        Path.Combine(state.DataFolderPath, outputFileName),
                        new BinaryWriteParameters { ModKey = ModKeyOption.NoCheck });
                }
                Console.WriteLine("Data Folder Path: " + state.DataFolderPath);
                throw new Exception("This error indicates that the patcher ran successfully. The final ESP was split due to Force ESP Splitting or master count. This error is intentional to prevent Synthesis from crashing and will be removed once ESP splitting is officially implemented in the Synthesis application.");
            }
            else
            {
                var contributingMods = new HashSet<ModKey>();
                foreach (var rec in state.PatchMod.EnumerateMajorRecords())
                {
                    if (!rec.FormKey.ModKey.Equals(state.PatchMod.ModKey))
                    {
                        contributingMods.Add(rec.FormKey.ModKey);
                    }
                }
                var masterCount = contributingMods.Count;
                Console.WriteLine($"Calculated master count: {masterCount} (based on contributing mods)");
                if (masterCount <= 250)
                {
                    // No splitting needed; let Synthesis handle the output naturally
                    Console.WriteLine("No ESP splitting needed (master count under 250). Letting Synthesis write the output ESP.");

                    if (settings.FlagOutputAsEsl)
                    {
                        bool canBeEsl = true;
                        uint newRecordCount = 0;

                        foreach (var rec in state.PatchMod.EnumerateMajorRecords())
                        {
                            if (rec.FormKey.ModKey.Equals(state.PatchMod.ModKey))
                            {
                                newRecordCount++;
                                if (rec.FormKey.ID < 0x800 || rec.FormKey.ID > 0xFFF)
                                {
                                    canBeEsl = false;
                                    Console.WriteLine($"Cannot flag output ESP as ESL: New record {rec.FormKey} has FormID outside ESL range (0x800 to 0xFFF).");
                                    break;
                                }
                            }
                        }

                        if (newRecordCount > 2048)
                        {
                            canBeEsl = false;
                            Console.WriteLine($"Cannot flag output ESP as ESL: Exceeds 2048 new records (found {newRecordCount}).");
                        }

                        if (canBeEsl)
                        {
                            state.PatchMod.ModHeader.Flags |= SkyrimModHeader.HeaderFlag.Small;
                            Console.WriteLine($"Flagged output ESP as ESL.");
                        }
                    }

                    var recordCount = state.PatchMod.EnumerateMajorRecords().Count();
                    Console.WriteLine($"Prepared single ESP for Synthesis output: Masters: {masterCount}, Records: {recordCount}");
                }
                else
                {
                    var splitter = new MultiModFileSplitter();
                    var splitMods = splitter.Split<ISkyrimMod, ISkyrimModGetter>(state.PatchMod, 250).ToList();
                    Console.WriteLine($"Split into {splitMods.Count} mods:");

                    foreach (var mod in splitMods)
                    {
                        mod.MasterReferences.Clear();
                        mod.MasterReferences.AddRange(state.PatchMod.MasterReferences.Select(m => m.DeepCopy()));
                    }

                    if (settings.FlagOutputAsEsl)
                    {
                        foreach (var mod in splitMods)
                        {
                            bool canBeEsl = true;
                            uint newRecordCount = 0;

                            foreach (var rec in mod.EnumerateMajorRecords())
                            {
                                if (rec.FormKey.ModKey.Equals(mod.ModKey))
                                {
                                    newRecordCount++;
                                    if (rec.FormKey.ID < 0x800 || rec.FormKey.ID > 0xFFF)
                                    {
                                        canBeEsl = false;
                                        Console.WriteLine($"Cannot flag split ESP as ESL: New record {rec.FormKey} has FormID outside ESL range (0x800 to 0xFFF).");
                                        break;
                                    }
                                }
                            }

                            if (newRecordCount > 2048)
                            {
                                canBeEsl = false;
                                Console.WriteLine($"Cannot flag split ESP as ESL: Exceeds 2048 new records (found {newRecordCount}).");
                            }

                            if (canBeEsl)
                            {
                                mod.ModHeader.Flags |= SkyrimModHeader.HeaderFlag.Small;
                                Console.WriteLine($"Flagged split ESP as ESL.");
                            }
                        }
                    }

                    for (int i = 0; i < splitMods.Count; i++)
                    {
                        var mod = splitMods[i];
                        string outputFileName = i == 0
                            ? state.PatchMod.ModKey.FileName.ToString()
                            : $"{state.PatchMod.ModKey.FileName.ToString().Replace(".esp", "")}_{i + 1}.esp";
                        Console.WriteLine($"Using Synthesis naming: {outputFileName}");

                        var recordCount = mod.EnumerateMajorRecords().Count();
                        Console.WriteLine($"Mod {i}: {outputFileName}, Records: {recordCount}");

                        mod.WriteToBinary(
                            Path.Combine(state.DataFolderPath, outputFileName),
                            new BinaryWriteParameters { ModKey = ModKeyOption.NoCheck });
                    }
                    Console.WriteLine("Data Folder Path: " + state.DataFolderPath);
                    throw new Exception("This error indicates that the patcher ran successfully. The final ESP was split due to Force ESP Splitting or master count. This error is intentional to prevent Synthesis from crashing and will be removed once ESP splitting is officially implemented in the Synthesis application.");
                }
            }
        }
    }
}