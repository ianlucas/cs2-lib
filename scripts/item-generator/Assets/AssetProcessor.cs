/*---------------------------------------------------------------------------------------------
 *  Copyright (c) Ian Lucas. All rights reserved.
 *  Licensed under the MIT License. See License.txt in the project root for license information.
 *--------------------------------------------------------------------------------------------*/

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ItemGenerator.GameFiles;
using SharpGLTF.Schema2;
using SkiaSharp;
using static ItemGenerator.Logging;

namespace ItemGenerator;

public static partial class AssetProcessor
{
    [GeneratedRegex(@"resource(?:_name)?:|\.vtex|\.vmat(?!\.json)|\.vcompmat(?!\.json)")]
    private static partial Regex UnrewrittenRefRegex();

    // Assets are named `{base}_{contentHash8}` (see ContentVersion), so names are only known
    // after bytes exist. Generation is bottom-up: textures first, then materials (whose JSON
    // embeds texture filenames) in dependency order, then models (whose GLBs embed material
    // filename stems). Items reference provisional names until ApplyAssetRenames patches them.
    public static async Task ProcessAssets(ItemGeneratorContext ctx)
    {
        if (ctx.NeededVpkPaths.Count > 0)
        {
            var vpkPaths = ctx.NeededVpkPaths.ToList();
            Log($"Resolving {FormatCount(vpkPaths.Count, "VPK asset")}...");
            if (ctx.SourceMode == Cs2SourceMode.WorkspaceDepot)
                await EnsureAssetPackages(ctx, vpkPaths);
            ResourceDecompiler.DecompileAssets(ctx, vpkPaths);
        }

        await ProcessImages(ctx);

        if (ctx.Mode == ItemGeneratorMode.Full)
        {
            PreProcessCompositeMaterials(ctx);
            PrepareModels(ctx);
            PreProcessMaterials(ctx);
            ProcessMaterialTextures(ctx);
            WriteMaterialMetadata(ctx);
            ResolveAgentPatchSlots(ctx);
            await FinalizeModels(ctx);
            ExportModelAnimations(ctx);
        }

        ApplyAssetRenames(ctx);

        if (ctx.Mode == ItemGeneratorMode.Full)
            PublishReducedCopies(ctx);
    }

    private static async Task ProcessImages(ItemGeneratorContext ctx)
    {
        if (ctx.ImagesToProcess.Count == 0)
            return;
        Log($"Processing {FormatCount(ctx.ImagesToProcess.Count, "image task")}...");

        var stagingDir = Path.Combine(Config.ItemGeneratorBuildDir, "images");
        Directory.CreateDirectory(stagingDir);

        var semaphore = new SemaphoreSlim(Math.Max(2, Math.Min(8, ctx.ImagesToProcess.Count)));
        var tasks = new List<Task>();
        var renameLock = new object();
        var total = ctx.ImagesToProcess.Count;
        var processed = 0;
        var lastMilestone = 0;

        foreach (var task in ctx.ImagesToProcess.Values)
        {
            if (TryReuseImageTask(task, out var cached))
            {
                ctx.AssetRenames[task.Provisional] = cached;
                continue;
            }
            tasks.Add(
                Task.Run(async () =>
                {
                    await semaphore.WaitAsync();
                    try
                    {
                        var final = ProcessImageTask(task, stagingDir);
                        if (final != null)
                            lock (renameLock)
                                ctx.AssetRenames[task.Provisional] = final;
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                    LogProgress(ref processed, ref lastMilestone, total);
                })
            );
        }

        await Task.WhenAll(tasks);
        Log($"Processed {FormatCount(ctx.ImagesToProcess.Count, "image task")}.");
    }

    private static bool TryReuseImageTask(PendingImageTask task, out string final)
    {
        final = "";
        if (!Config.IsAssetReuseEnabled())
            return false;

        var imagesDir = Path.Combine(Config.OutputDir, "images");
        if (!Directory.Exists(imagesDir))
            return false;
        var baseName = Path.GetFileName(task.FinalBase);
        var suffix = task.FinalSuffix != null ? $"_{task.FinalSuffix}" : "";
        var matches = Directory.GetFiles(imagesDir, $"{baseName}_????????{suffix}.webp");
        if (matches.Length != 1)
            return false;

        if (task is PaintImageTask)
        {
            var stem = Path.GetFileNameWithoutExtension(matches[0]);
            if (
                !Config.PaintImageSuffixes.All(s =>
                    File.Exists(Path.Combine(imagesDir, $"{stem}_{s}.webp"))
                )
            )
                return false;
        }

        final = $"/images/{Path.GetFileName(matches[0])}";
        return true;
    }

    // Encodes one image task into the staging dir, hashes the output, and moves it to its final
    // content-addressed name. Returns the final name, or null when the source is unavailable.
    private static string? ProcessImageTask(PendingImageTask task, string stagingDir)
    {
        var stagedBase = Path.Combine(
            stagingDir,
            Path.GetFileNameWithoutExtension(task.Provisional)
        );
        switch (task)
        {
            case RegularImageTask regular:
            {
                var staged = $"{stagedBase}.webp";
                return ConvertToWebp(regular.LocalPath, staged) ? PromoteImage(staged, task) : null;
            }
            case GraffitiImageTask graffiti:
            {
                var staged = $"{stagedBase}.webp";
                return ColorizeGraffitiImage(graffiti.LocalPath, graffiti.HexColor, staged)
                    ? PromoteImage(staged, task)
                    : null;
            }
            case SvgImageTask svg:
            {
                var staged = $"{stagedBase}.webp";
                return ConvertSvgToWebp(svg.LocalPath, staged) ? PromoteImage(staged, task) : null;
            }
            case PaintImageTask paint:
            {
                var produced = new List<(string Suffix, string Staged, string Hash)>();
                foreach (var (src, suffix) in paint.LocalPaths)
                {
                    var staged = $"{stagedBase}_{suffix}.webp";
                    if (ConvertToWebp(src, staged))
                        produced.Add((suffix, staged, ContentVersion.HashFileFull(staged)));
                }
                if (produced.Count == 0)
                    return null;

                // Consumers derive the _light/_medium/_heavy URLs from the base URL (see
                // economy.ts getImageUrl), so the whole wear set must share one version token.
                var token = ContentVersion.Combine(produced.Select(p => p.Hash));
                var baseFilename = $"{paint.FinalBase}_{token}.webp";
                // The base image has always been a re-encode of the first variant's source;
                // copying the staged variant is byte-identical and cheaper.
                CopyToOutput(produced[0].Staged, baseFilename, move: false);
                foreach (var (suffix, staged, _) in produced)
                    CopyToOutput(staged, $"{paint.FinalBase}_{token}_{suffix}.webp", move: true);
                return baseFilename;
            }
            default:
                return null;
        }
    }

    private static string PromoteImage(string staged, PendingImageTask task)
    {
        var suffix = task.FinalSuffix != null ? $"_{task.FinalSuffix}" : "";
        var final = $"{task.FinalBase}_{ContentVersion.HashFile(staged)}{suffix}.webp";
        CopyToOutput(staged, final, move: true);
        return final;
    }

    private static void CopyToOutput(string srcPath, string destFilename, bool move)
    {
        var outPath = Path.Combine(Config.OutputDir, destFilename.TrimStart('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        if (move)
            File.Move(srcPath, outPath, true);
        else
            File.Copy(srcPath, outPath, true);
    }

    // Rewrites provisional asset references on items to their final content-addressed names.
    // ModelPath is patched separately by FinalizeModels (the .glb/.json pair move together).
    private static void ApplyAssetRenames(ItemGeneratorContext ctx)
    {
        if (ctx.AssetRenames.Count == 0)
            return;
        string? Map(string? value) =>
            value != null && ctx.AssetRenames.TryGetValue(value, out var final) ? final : value;

        foreach (var item in ctx.Items.Values)
        {
            item.ImagePath = Map(item.ImagePath);
            item.CollectionImagePath = Map(item.CollectionImagePath);
            item.SpecialsImagePath = Map(item.SpecialsImagePath);
            item.MaterialPath = Map(item.MaterialPath);
        }
    }

    private static void PrepareModels(ItemGeneratorContext ctx)
    {
        HydrateReusedModelData(ctx);
        if (ctx.ModelsToProcess.Count == 0)
            return;
        Log($"Preparing {FormatCount(ctx.ModelsToProcess.Count, "model")}...");
        ResourceDecompiler.DecompileModelAssets(ctx, ctx.ModelsToProcess);
        ExtractModelData(ctx);
    }

    // Runs after WriteMaterialMetadata: PatchGlbAssets renames GLB material slots to the final
    // content-hashed material filename stems, so models must be hashed after materials settle.
    private static async Task FinalizeModels(ItemGeneratorContext ctx)
    {
        if (ctx.ModelsToProcess.Count == 0)
            return;
        Log($"Finalizing {FormatCount(ctx.ModelsToProcess.Count, "model")}...");

        // Pass 1: patch + stub each model, collecting the GLBs to compress.
        var stubbed = new List<(string VpkPath, PendingModelTask Model, string GlbPath)>();
        foreach (var (vpkPath, model) in ctx.ModelsToProcess)
        {
            var modelDir = Path.Combine(Config.DecompiledDir, Path.GetDirectoryName(vpkPath)!);
            var baseName = Path.GetFileNameWithoutExtension(vpkPath).Replace(".vmdl", "");
            var glbPath = Path.Combine(modelDir, $"{baseName}.glb");

            if (!File.Exists(glbPath))
                continue;

            EnsureGlbSatelliteTextures(glbPath);
            if (model.Agent != null)
            {
                // An agent's textures are EMBEDDED, not stubbed, and its material slots keep VRF's
                // names: with nothing published separately there is no content-hashed material
                // filename to rename them to, and the consumer matches on `extras.vmat` anyway.
                await FinalizeAgentModel(ctx, vpkPath, model, glbPath);
            }
            else
            {
                PatchGlbAssets(ctx, glbPath);
                StubModelTextures(glbPath);
            }
            if (model.Pet != null)
                WritePetModelData(ctx, vpkPath, model);
            stubbed.Add((vpkPath, model, glbPath));
        }

        // Compress geometry with EXT_meshopt_compression before hashing, so the version hash
        // reflects the compressed bytes.
        await OptimizeGlbsMeshopt(
            stubbed.Select(s => (s.GlbPath, Flags: GetGlbFlags(ctx, s.VpkPath))).ToList()
        );

        // Pass 2: hash, version, and move each compressed GLB into the output tree. The .glb, the
        // .json and the .collider.json share one token over every file's bytes so the set stays in
        // sync. A model with no cloth collider contributes an empty hash, which Combine drops, so
        // adding the third member left every existing model URL where it was.
        foreach (var (vpkPath, model, glbPath) in stubbed)
        {
            var modelDataPath = Path.Combine(Config.OutputDir, model.ModelData.TrimStart('/'));
            var colliderPath = ClothColliderPathOf(modelDataPath);
            var dependencyHash = ContentVersion.Combine([
                ContentVersion.HashFileFull(glbPath),
                File.Exists(modelDataPath) ? ContentVersion.HashFileFull(modelDataPath) : "",
                File.Exists(colliderPath) ? ContentVersion.HashFileFull(colliderPath) : "",
            ]);

            var versionedBase = $"{model.Base}_{dependencyHash}";
            var versionedPlayerModel = $"/models/{versionedBase}.glb";
            var versionedModelData = $"/models/{versionedBase}.json";

            var destGlb = Path.Combine(Config.OutputDir, versionedPlayerModel.TrimStart('/'));
            var destData = Path.Combine(Config.OutputDir, versionedModelData.TrimStart('/'));
            Directory.CreateDirectory(Path.GetDirectoryName(destGlb)!);
            File.Move(glbPath, destGlb, true);
            if (File.Exists(modelDataPath))
                File.Move(modelDataPath, destData, true);
            if (File.Exists(colliderPath))
                File.Move(colliderPath, ClothColliderPathOf(destData), true);

            ctx.ModelMaterialsByPath[versionedPlayerModel] = ReadModelMaterials(destGlb);
            UpdateModelAssetReferences(ctx, model, versionedPlayerModel, versionedModelData);
        }

        Log($"Processed {FormatCount(ctx.ModelsToProcess.Count, "model")}.");
    }

    // Adds a `pet` block to a pet's model data: `styles`, the published material files of each
    // material group indexed by style (0 is the default group, and every entry lines up with the
    // .glb's material slots in the default group's order), and `scale` when the client draws the
    // model at other than 1. It runs here rather than when the model data is first written because
    // a material's published name is its content hash, which does not exist until
    // WriteMaterialMetadata has run -- and before the model is hashed, so the block is part of the
    // version token.
    private static void WritePetModelData(
        ItemGeneratorContext ctx,
        string vpkPath,
        PendingModelTask model
    )
    {
        ctx.PetPoseSequences[vpkPath] = [];
        var modelDataPath = Path.Combine(Config.OutputDir, model.ModelData.TrimStart('/'));
        if (!File.Exists(modelDataPath))
            return;

        Dictionary<string, object?> data;
        using (var document = JsonDocument.Parse(File.ReadAllText(modelDataPath)))
        {
            if (ConvertJsonElement(document.RootElement) is not Dictionary<string, object?> parsed)
                return;
            data = parsed;
        }

        ctx.PetPoseSequences[vpkPath] = PetModelData.ReadPoseSequences(
            (
                data.GetValueOrDefault("m_modelInfo") as Dictionary<string, object?>
            )?.GetValueOrDefault("m_keyValueText") as Dictionary<string, object?>
        );

        var pet = new Dictionary<string, object?>();
        if (model.Pet?.Scale is { } scale)
            pet["scale"] = scale;
        if (PetModelData.ReadStyles(data) is { } styles)
        {
            pet["styles"] = styles
                .Select(materials =>
                    materials
                        .Select(material =>
                        {
                            var resolved = MaterialPaths.ResolveMaterialResourcePath(ctx, material);
                            return ctx.MaterialFilenameByPath.TryGetValue(
                                resolved,
                                out var filename
                            )
                                ? $"/materials/{filename}"
                                : throw new InvalidOperationException(
                                    $"Pet material '{material}' was not published."
                                );
                        })
                        .ToList()
                )
                .ToList();
        }
        if (pet.Count == 0)
            return;

        data["pet"] = pet;
        File.WriteAllText(modelDataPath, JsonSerializer.Serialize(data));
    }

    // A model's cloth collider sits beside its model data under the same stem, so a consumer
    // derives the URL the same way it derives the model data's (economy.ts getColliderDataUrl).
    private static string ClothColliderPathOf(string modelDataPath) =>
        Path.ChangeExtension(modelDataPath, null) + ".collider.json";

    private static void ExtractModelData(ItemGeneratorContext ctx)
    {
        var entries = ctx
            .ModelsToProcess.Select(kv =>
                (
                    VpkPath: kv.Key,
                    TargetFilename: kv.Value.PlayerModel,
                    Agent: kv.Value.Agent,
                    Pet: kv.Value.Pet,
                    DefaultMeshGroupOnly: kv.Value.DefaultMeshGroupOnly
                )
            )
            .ToList();
        var results = MetadataExtractor.ExtractModelMetadata(ctx, entries);

        for (int i = 0; i < results.Count; i++)
        {
            var result = results[i];
            var vpkPath = entries[i].VpkPath;
            if (!ctx.ModelsToProcess.TryGetValue(vpkPath, out var model))
                continue;

            if (result.Agent != null)
                ctx.AgentModelExports[vpkPath] = result.Agent;
            if (result.KeepMeshes != null)
                ctx.ModelKeepMeshes[vpkPath] = result.KeepMeshes;
            if (result.PetPose != null)
            {
                // Handed to item-generator-glb.ts as a file, as an agent's pose is in its spec.
                var posePath = Path.Combine(
                    Config.ItemGeneratorBuildDir,
                    "pet-poses",
                    $"{model.Base}_{model.Crc}.json"
                );
                Directory.CreateDirectory(Path.GetDirectoryName(posePath)!);
                File.WriteAllText(posePath, JsonSerializer.Serialize(result.PetPose));
                ctx.PetPosePaths[vpkPath] = posePath;
            }

            foreach (var material in result.Materials)
            {
                var normalized = MaterialPaths.NormalizeMaterialResourcePath(material);
                // An agent's materials stay OUT of the material pipeline: its textures are embedded
                // in its .glb, so there is no separate material JSON for a consumer to fetch and no
                // content-addressed texture to publish. Everything the consumer needs about them
                // rides in the .glb's own `extras.vmat`. See FinalizeAgentModel.
                if (model.Agent == null)
                    ctx.MaterialsToProcess.Add(normalized);
                model.DirectMaterials.Add(normalized);
            }

            if (result.Data != null)
            {
                var json = JsonSerializer.Serialize(result.Data);
                var outPath = Path.Combine(Config.OutputDir, "models", result.Filename);
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                File.WriteAllText(outPath, json);

                var playerModelPath = $"/models/{Path.ChangeExtension(result.Filename, ".glb")}";
                if (result.Data is Dictionary<string, object?> dataDict)
                    ApplyModelMetadata(ctx, playerModelPath, dataDict);
            }

            if (result.ClothCollider != null)
            {
                var modelDataPath = Path.Combine(Config.OutputDir, "models", result.Filename);
                var colliderPath = ClothColliderPathOf(modelDataPath);
                Directory.CreateDirectory(Path.GetDirectoryName(colliderPath)!);
                File.WriteAllText(colliderPath, JsonSerializer.Serialize(result.ClothCollider));

                // Flagged on the item so a consumer knows the sibling file is there to fetch.
                // Most models have no collider — knives carry no FeModel at all — and a keychain
                // hangs uncollided on those rather than the fetch 404ing.
                var playerModelPath = $"/models/{Path.ChangeExtension(result.Filename, ".glb")}";
                ApplyColliderMetadata(ctx, playerModelPath);
            }
        }
    }

    private static void HydrateReusedModelData(ItemGeneratorContext ctx)
    {
        foreach (var playerModelPath in ctx.ReusedModelPaths)
        {
            var dataPath = Path.Combine(
                Config.OutputDir,
                Path.ChangeExtension(playerModelPath.TrimStart('/'), ".json")
            );
            if (!File.Exists(dataPath))
                throw new FileNotFoundException($"Cached model data not found: {dataPath}");

            using var document = JsonDocument.Parse(File.ReadAllText(dataPath));
            if (ConvertJsonElement(document.RootElement) is Dictionary<string, object?> data)
                ApplyModelMetadata(ctx, playerModelPath, data);

            var colliderPath = ClothColliderPathOf(dataPath);
            if (File.Exists(colliderPath))
                ApplyColliderMetadata(ctx, playerModelPath);

            ctx.ModelMaterialsByPath[playerModelPath] = ReadModelMaterials(
                Path.Combine(Config.OutputDir, playerModelPath.TrimStart('/'))
            );
        }
    }

    private static object? ConvertJsonElement(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => element
                .EnumerateObject()
                .ToDictionary(
                    property => property.Name,
                    property => ConvertJsonElement(property.Value)
                ),
            JsonValueKind.Array => element.EnumerateArray().Select(ConvertJsonElement).ToList(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number when element.TryGetInt64(out var integer) => integer,
            JsonValueKind.Number => element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };

    private static void ApplyModelMetadata(
        ItemGeneratorContext ctx,
        string playerModelPath,
        Dictionary<string, object?> dataDict
    )
    {
        // A pet's colour variants are the model's material groups. Only the count reaches the
        // catalog, where it bounds an inventory item's style; the table is the model data's own
        // `pet.styles` (WritePetModelData).
        var pets = ctx
            .Items.Values.Where(item =>
                item.ModelPath == playerModelPath && item.Type == CS2ItemType.Pet
            )
            .ToList();
        if (pets.Count > 0 && PetModelData.ReadStyles(dataDict) is { } styles)
        {
            foreach (var pet in pets)
                pet.StyleCount = styles.Count - 1;
        }

        if (
            dataDict.TryGetValue("m_modelInfo", out var modelInfoObj)
            && modelInfoObj is Dictionary<string, object?> modelInfo
            && modelInfo.TryGetValue("m_keyValueText", out var kvTextObj)
            && kvTextObj is Dictionary<string, object?> kvText
        )
        {
            if (
                kvText.TryGetValue("StickerMarkup", out var stickerMarkupObj)
                && stickerMarkupObj is List<object?> stickerMarkup
            )
            {
                var stickerSchemaCount = stickerMarkup.Count(s =>
                    s is Dictionary<string, object?> d
                    && d.TryGetValue("Mesh", out var mesh)
                    && mesh?.ToString() == "body_hd"
                );
                var legacyStickerSchemaCount = stickerMarkup.Count - stickerSchemaCount;
                var hdOffsetBounds = ComputeStickerOffsetBounds(stickerMarkup, hd: true);
                var legacyOffsetBounds = ComputeStickerOffsetBounds(stickerMarkup, hd: false);

                foreach (var item in ctx.Items.Values)
                {
                    if (item.ModelPath != playerModelPath)
                        continue;
                    item.StickerSchemaCount = stickerSchemaCount > 0 ? stickerSchemaCount : null;
                    item.LegacyStickerSchemaCount =
                        legacyStickerSchemaCount > 0 ? legacyStickerSchemaCount : null;
                    if (hdOffsetBounds is { } hd)
                    {
                        item.StickerOffsetXMin = hd.XMin;
                        item.StickerOffsetXMax = hd.XMax;
                        item.StickerOffsetYMin = hd.YMin;
                        item.StickerOffsetYMax = hd.YMax;
                    }
                    if (legacyOffsetBounds is { } legacy)
                    {
                        item.LegacyStickerOffsetXMin = legacy.XMin;
                        item.LegacyStickerOffsetXMax = legacy.XMax;
                        item.LegacyStickerOffsetYMin = legacy.YMin;
                        item.LegacyStickerOffsetYMax = legacy.YMax;
                    }
                }
            }

            if (
                kvText.TryGetValue("KeychainMarkup", out var keychainMarkupObj)
                && keychainMarkupObj is List<object?> keychainMarkup
            )
            {
                var hdKeychainBounds = ComputeKeychainPositionBounds(
                    keychainMarkup,
                    legacyModel: false
                );
                var legacyKeychainBounds = ComputeKeychainPositionBounds(
                    keychainMarkup,
                    legacyModel: true
                );
                var hdKeychainDefaultLocation = FindKeychainDefaultLocation(
                    keychainMarkup,
                    legacyModel: false
                );
                var legacyKeychainDefaultLocation = FindKeychainDefaultLocation(
                    keychainMarkup,
                    legacyModel: true
                );

                if (hdKeychainBounds == null && legacyKeychainBounds == null)
                    return;
                foreach (var item in ctx.Items.Values)
                {
                    if (item.ModelPath != playerModelPath)
                        continue;
                    item.KeychainDefaultLocation = hdKeychainDefaultLocation;
                    item.LegacyKeychainDefaultLocation = legacyKeychainDefaultLocation;
                    if (hdKeychainBounds is { } hd)
                    {
                        item.KeychainPositionXMin = hd.XMin;
                        item.KeychainPositionXMax = hd.XMax;
                        item.KeychainPositionYMin = hd.YMin;
                        item.KeychainPositionYMax = hd.YMax;
                        item.KeychainPositionZMin = hd.ZMin;
                        item.KeychainPositionZMax = hd.ZMax;
                    }
                    if (legacyKeychainBounds is { } legacy)
                    {
                        item.LegacyKeychainPositionXMin = legacy.XMin;
                        item.LegacyKeychainPositionXMax = legacy.XMax;
                        item.LegacyKeychainPositionYMin = legacy.YMin;
                        item.LegacyKeychainPositionYMax = legacy.YMax;
                        item.LegacyKeychainPositionZMin = legacy.ZMin;
                        item.LegacyKeychainPositionZMax = legacy.ZMax;
                    }
                }
            }
        }
    }

    private static void ApplyColliderMetadata(ItemGeneratorContext ctx, string playerModelPath)
    {
        foreach (var item in ctx.Items.Values)
        {
            if (item.ModelPath == playerModelPath)
                item.HasColliderData = true;
        }
    }

    // Mirrors CS2_STICKER_OFFSET_FACTOR in src/economy-constants.ts: the quantization step for the
    // emitted sticker-offset bounds. 4 decimals matches the StickerMarkup offset authoring precision.
    private const double StickerOffsetFactor = 0.0001;

    // Mirrors CS2_KEYCHAIN_POSITION_FACTOR in src/economy-constants.ts: the quantization step for the
    // emitted keychain-position bounds.
    private const double KeychainPositionFactor = 0.0001;

    // Per-LOD bounds for how far a sticker's x/y can be nudged from its slot default and still land
    // on the body's stickerable surface. The stored x/y are deltas from each slot's StickerMarkup
    // `Offset`, and the engine bakes the placeable surface as `Polygons.Vertices` in the same
    // engine sticker-UV space (shared across a mesh's slots). The widest valid delta for any slot is
    // therefore the placeable bounding box shifted by the slot-offset extremes: an app rules out
    // anything outside [Min, Max]; inside, it may still miss the (non-rectangular) surface and simply
    // not render. Mins are floored and maxes ceiled outward so rounding never rejects a valid nudge.
    private static (double XMin, double XMax, double YMin, double YMax)? ComputeStickerOffsetBounds(
        List<object?> stickerMarkup,
        bool hd
    )
    {
        double polyXMin = double.PositiveInfinity,
            polyXMax = double.NegativeInfinity;
        double polyYMin = double.PositiveInfinity,
            polyYMax = double.NegativeInfinity;
        double offXMin = double.PositiveInfinity,
            offXMax = double.NegativeInfinity;
        double offYMin = double.PositiveInfinity,
            offYMax = double.NegativeInfinity;
        var hasPolygon = false;
        var hasOffset = false;

        foreach (var entry in stickerMarkup)
        {
            if (entry is not Dictionary<string, object?> markup)
                continue;
            var isHd = markup.TryGetValue("Mesh", out var mesh) && mesh?.ToString() == "body_hd";
            if (isHd != hd)
                continue;

            if (
                markup.TryGetValue("Offset", out var offsetObj)
                && offsetObj is List<object?> offset
                && offset.Count >= 2
                && TryParseDouble(offset[0], out var ox)
                && TryParseDouble(offset[1], out var oy)
            )
            {
                offXMin = Math.Min(offXMin, ox);
                offXMax = Math.Max(offXMax, ox);
                offYMin = Math.Min(offYMin, oy);
                offYMax = Math.Max(offYMax, oy);
                hasOffset = true;
            }

            if (
                markup.TryGetValue("Polygons", out var polygonsObj)
                && polygonsObj is List<object?> polygons
            )
            {
                foreach (var polygonObj in polygons)
                {
                    if (polygonObj is not Dictionary<string, object?> polygon)
                        continue;
                    if (
                        !polygon.TryGetValue("Vertices", out var verticesObj)
                        || verticesObj is not List<object?> vertices
                    )
                        continue;
                    for (var i = 0; i + 1 < vertices.Count; i += 2)
                    {
                        if (
                            !TryParseDouble(vertices[i], out var vx)
                            || !TryParseDouble(vertices[i + 1], out var vy)
                        )
                            continue;
                        polyXMin = Math.Min(polyXMin, vx);
                        polyXMax = Math.Max(polyXMax, vx);
                        polyYMin = Math.Min(polyYMin, vy);
                        polyYMax = Math.Max(polyYMax, vy);
                        hasPolygon = true;
                    }
                }
            }
        }

        if (!hasPolygon || !hasOffset)
            return null;
        return (
            QuantizeOutward(polyXMin - offXMax, up: false),
            QuantizeOutward(polyXMax - offXMin, up: true),
            QuantizeOutward(polyYMin - offYMax, up: false),
            QuantizeOutward(polyYMax - offYMin, up: true)
        );
    }

    // Per-LOD bounds for where a keychain can sit on the body. KeychainMarkup quads (Corners:
    // 4 corners x XYZ, bone space) are the placeable surfaces, and the stored keychain x/y/z are
    // absolute coordinates in that same space, so the bounds are the corners' axis-aligned
    // bounding box across every quad of the LOD (LegacyModel selects the legacy or HD set). An
    // app rules out anything outside [Min, Max]; inside, it may still miss a (non-rectangular)
    // surface and simply not render. Mins are floored and maxes ceiled outward so rounding never
    // rejects a valid placement.
    private static (
        double XMin,
        double XMax,
        double YMin,
        double YMax,
        double ZMin,
        double ZMax
    )? ComputeKeychainPositionBounds(List<object?> keychainMarkup, bool legacyModel)
    {
        double xMin = double.PositiveInfinity,
            xMax = double.NegativeInfinity;
        double yMin = double.PositiveInfinity,
            yMax = double.NegativeInfinity;
        double zMin = double.PositiveInfinity,
            zMax = double.NegativeInfinity;
        var hasCorner = false;

        foreach (var entry in keychainMarkup)
        {
            if (entry is not Dictionary<string, object?> markup)
                continue;
            if (IsMarkupFlagSet(markup, "LegacyModel") != legacyModel)
                continue;

            if (
                !markup.TryGetValue("Corners", out var cornersObj)
                || cornersObj is not List<object?> corners
            )
                continue;
            for (var i = 0; i + 2 < corners.Count; i += 3)
            {
                if (
                    !TryParseDouble(corners[i], out var x)
                    || !TryParseDouble(corners[i + 1], out var y)
                    || !TryParseDouble(corners[i + 2], out var z)
                )
                    continue;
                xMin = Math.Min(xMin, x);
                xMax = Math.Max(xMax, x);
                yMin = Math.Min(yMin, y);
                yMax = Math.Max(yMax, y);
                zMin = Math.Min(zMin, z);
                zMax = Math.Max(zMax, z);
                hasCorner = true;
            }
        }

        if (!hasCorner)
            return null;
        return (
            QuantizeOutward(xMin, up: false, KeychainPositionFactor),
            QuantizeOutward(xMax, up: true, KeychainPositionFactor),
            QuantizeOutward(yMin, up: false, KeychainPositionFactor),
            QuantizeOutward(yMax, up: true, KeychainPositionFactor),
            QuantizeOutward(zMin, up: false, KeychainPositionFactor),
            QuantizeOutward(zMax, up: true, KeychainPositionFactor)
        );
    }

    private static List<double>? FindKeychainDefaultLocation(
        List<object?> keychainMarkup,
        bool legacyModel
    )
    {
        foreach (var entry in keychainMarkup)
        {
            if (
                entry is not Dictionary<string, object?> markup
                || IsMarkupFlagSet(markup, "LegacyModel") != legacyModel
                || !IsMarkupFlagSet(markup, "DefaultLocation")
                || !markup.TryGetValue("Corners", out var cornersObj)
                || cornersObj is not List<object?> { Count: 12 } corners
            )
                continue;
            var location = new List<double>();
            foreach (var corner in corners)
            {
                if (!TryParseDouble(corner, out var value))
                    return null;
                location.Add(Math.Round(value, 4));
            }
            return location;
        }
        return null;
    }

    private static bool IsMarkupFlagSet(Dictionary<string, object?> markup, string key)
    {
        return markup.TryGetValue(key, out var value)
            && value?.ToString() is { } text
            && (text.Equals("true", StringComparison.OrdinalIgnoreCase) || text == "1");
    }

    private static bool TryParseDouble(object? value, out double result)
    {
        result = 0;
        return value is string s
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    }

    private static double QuantizeOutward(
        double value,
        bool up,
        double factor = StickerOffsetFactor
    )
    {
        var steps = up ? Math.Ceiling(value / factor) : Math.Floor(value / factor);
        return Math.Round(steps * factor, 4);
    }

    private static void PreProcessCompositeMaterials(ItemGeneratorContext ctx)
    {
        var pending = ctx
            .CompositeMaterialsToProcess.Where(p => !ctx.CompositeMaterialDataByPath.ContainsKey(p))
            .ToList();
        if (pending.Count == 0)
            return;

        Log($"Extracting {FormatCount(pending.Count, "composite material")}...");
        var processed = new HashSet<string>(ctx.CompositeMaterialDataByPath.Keys);
        var queue = new HashSet<string>(pending);
        // BFS discovers more refs as it goes, so report progress against the initial pending
        // count (the bulk) and cap at it; the discovered tail finishes under the closing summary.
        var reportProgress = pending.Count >= 100;
        var reported = 0;
        var lastMilestone = 0;

        while (queue.Count > 0)
        {
            var batch = queue.ToList();
            queue.Clear();

            var results = MetadataExtractor.ExtractCompositeMaterialMetadata(ctx, batch);
            foreach (var result in results)
            {
                processed.Add(result.VcompmatPath);
                ctx.CompositeMaterialDataByPath[result.VcompmatPath] = result.Data;

                foreach (var vmat in result.VmatRefs)
                {
                    try
                    {
                        var resolved = MaterialPaths.ResolveMaterialResourcePath(ctx, vmat);
                        ctx.MaterialsToProcess.Add(resolved);
                    }
                    catch { }
                }
                foreach (var vtex in result.VtexRefs)
                    AddTextureToProcess(ctx, vtex);
                foreach (var child in result.CompositeMaterialRefs)
                {
                    try
                    {
                        var normalized = MaterialPaths.ResolveMaterialResourcePath(ctx, child);
                        ctx.CompositeMaterialsToProcess.Add(normalized);
                        if (!processed.Contains(normalized) && !queue.Contains(normalized))
                            queue.Add(normalized);
                    }
                    catch { }
                }

                if (reportProgress && reported < pending.Count)
                    LogProgress(ref reported, ref lastMilestone, pending.Count);
            }
        }

        Log(
            $"Extracted {FormatCount(processed.Count, "composite material")} and found {FormatCount(ctx.MaterialsToProcess.Count, "material reference")}."
        );
    }

    private static void PreProcessMaterials(ItemGeneratorContext ctx)
    {
        var pending = ctx
            .MaterialsToProcess.Where(p => !ctx.MaterialDataByPath.ContainsKey(p))
            .ToList();
        if (pending.Count == 0)
            return;

        Log($"Extracting {FormatCount(pending.Count, "material")}...");
        var processed = new HashSet<string>(ctx.MaterialDataByPath.Keys);
        var queue = new HashSet<string>(pending);
        // BFS discovers more refs as it goes, so report progress against the initial pending
        // count (the bulk) and cap at it; the discovered tail finishes under the closing summary.
        var reportProgress = pending.Count >= 100;
        var reported = 0;
        var lastMilestone = 0;

        while (queue.Count > 0)
        {
            var batch = queue.ToList();
            queue.Clear();

            var results = MetadataExtractor.ExtractMaterialMetadata(ctx, batch);
            foreach (var result in results)
            {
                processed.Add(result.VmatPath);
                ctx.MaterialDataByPath[result.VmatPath] = result.Data;

                foreach (var vtex in result.VtexRefs)
                    AddTextureToProcess(ctx, vtex);
                foreach (var vmat in result.VmatRefs)
                {
                    try
                    {
                        var normalized = MaterialPaths.ResolveMaterialResourcePath(ctx, vmat);
                        ctx.MaterialsToProcess.Add(normalized);
                        if (!processed.Contains(normalized) && !queue.Contains(normalized))
                            queue.Add(normalized);
                    }
                    catch { }
                }

                if (reportProgress && reported < pending.Count)
                    LogProgress(ref reported, ref lastMilestone, pending.Count);
            }
        }

        Log(
            $"Extracted {FormatCount(processed.Count, "material")} and found {FormatCount(ctx.TexturesToProcess.Count, "texture reference")}."
        );
    }

    private static void ProcessMaterialTextures(ItemGeneratorContext ctx)
    {
        if (Config.IsAssetReuseEnabled())
        {
            foreach (var vtexPath in ctx.TexturesToProcess)
                TryReuseMaterialTexture(ctx, vtexPath);
        }

        var pending = ctx
            .TexturesToProcess.Where(p => !ctx.TextureFilenameByPath.ContainsKey(p))
            .ToList();
        if (pending.Count == 0)
            return;

        Log($"Processing {FormatCount(pending.Count, "material texture")}...");

        var compiledPaths = pending.Select(MaterialPaths.ToCompiledMaterialResourcePath).ToList();
        ResourceDecompiler.DecompileAssets(ctx, compiledPaths);

        var stagingDir = Path.Combine(Config.ItemGeneratorBuildDir, "textures");
        Directory.CreateDirectory(stagingDir);

        // Per-property encode tiers, owned by StickerTextureOptimization (sticker textures),
        // WeaponTextureOptimization (weapon/knife textures), GloveTextureOptimization (glove textures),
        // PatchTextureOptimization (patch artwork), PetTextureOptimization (pet textures) and
        // KeychainTextureOptimization (charm textures). Each classifier drops any texture that is
        // also bound outside its own family, so a texture shared between two families is dropped by
        // both and stays lossless. The one place two scopes can still agree is a charm-only texture on
        // a property the weapon file targets too -- a charm material is a csgo_weapon.vfx material, and
        // the weapon file only excludes the keychain ASSET TREE. Both such textures in the build today
        // are shared engine defaults (a 1x1 and a 16x16 g_tMetalness constant, 0 K either way); the
        // lookup order below resolves them to the weapon tier they already ship with. Every other
        // texture stays lossless -- a job with no `encode` descriptor takes the default lossless path
        // in item-generator-webp.ts, so its bytes, and the hash in its filename, stay stable.
        string? ResolveTexture(string path)
        {
            try
            {
                return MaterialPaths.ResolveMaterialResourcePath(ctx, path);
            }
            catch
            {
                return null;
            }
        }
        // INPUT_SKIP_TEXTURE_OPTIMIZATION resolves no tier at all, putting every texture on that same
        // default path -- an unoptimized build to compare a tuned one against.
        var optimize = !Config.IsTextureOptimizationSkipped();
        if (!optimize)
            Log("Texture optimization skipped by input (INPUT_SKIP_TEXTURE_OPTIMIZATION).");

        Dictionary<string, StickerTextureTier> stickerTiers = optimize
            ? StickerTextureOptimization.ResolveTextureTiers(
                ctx.MaterialDataByPath.Values.Concat(ctx.CompositeMaterialDataByPath.Values),
                ResolveTexture
            )
            : [];
        Dictionary<string, WeaponTextureTier> weaponTiers = optimize
            ? WeaponTextureOptimization.ResolveTextureTiers(
                ctx.MaterialDataByPath.Values,
                ctx.CompositeMaterialDataByPath.Values,
                ResolveTexture
            )
            : [];
        // Keyed by resource path, unlike the two above: the glove scope rule admits the shared
        // character shader only under a glove arm model. Composites are not passed because a glove
        // composite binds no texture of its own (see GloveTextureOptimization).
        Dictionary<string, GloveTextureTier> gloveTiers = optimize
            ? GloveTextureOptimization.ResolveTextureTiers(ctx.MaterialDataByPath, ResolveTexture)
            : [];
        // Keyed by resource path for the same reason as gloves: the patch scope admits the shared
        // character shader only under `/patches/`.
        Dictionary<string, GloveTextureTier> patchTiers = optimize
            ? PatchTextureOptimization.ResolveTextureTiers(ctx.MaterialDataByPath, ResolveTexture)
            : [];
        // Keyed by resource path once more: the pet scope admits the shared character and prop
        // shaders only under a pet model's material tree.
        Dictionary<string, GloveTextureTier> petTiers = optimize
            ? PetTextureOptimization.ResolveTextureTiers(ctx.MaterialDataByPath, ResolveTexture)
            : [];
        // Composites are passed as never-keychain: the only one a charm reaches is the display case's
        // weapon paint composite, whose bindings must count as foreign (see KeychainTextureOptimization).
        Dictionary<string, KeychainTextureTier> keychainTiers = optimize
            ? KeychainTextureOptimization.ResolveTextureTiers(
                ctx.MaterialDataByPath.Values,
                ctx.CompositeMaterialDataByPath.Values,
                ResolveTexture
            )
            : [];
        var manifestJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System
                .Text
                .Json
                .Serialization
                .JsonIgnoreCondition
                .WhenWritingNull,
        };

        var encodeJobs = new List<(string ResolvedVtexPath, string StagedPath)>();
        var manifestLines = new List<string>();

        foreach (var vtexPath in pending)
        {
            var resolvedVtexPath = MaterialPaths.ResolveMaterialResourcePath(ctx, vtexPath);
            var vpkPath = MaterialPaths.ToCompiledMaterialResourcePath(resolvedVtexPath);
            if (!ctx.VpkIndex.ContainsKey(vpkPath))
                continue;

            var basePath = Path.Combine(
                Config.DecompiledDir,
                Path.GetDirectoryName(resolvedVtexPath)!,
                Path.GetFileNameWithoutExtension(resolvedVtexPath).Replace(".vtex", "")
            );
            var pngPath = $"{basePath}.png";
            var exrPath = $"{basePath}.exr";

            if (File.Exists(pngPath))
            {
                var stagedPath = Path.Combine(stagingDir, $"{encodeJobs.Count}.webp");
                // Default: verbatim lossless WebP. A texture bound to a tuned property instead carries
                // an `encode` descriptor selecting its tier, tagged with the family that owns it.
                object? encode =
                    weaponTiers.TryGetValue(resolvedVtexPath, out var weaponTier) ? weaponTier
                    : gloveTiers.TryGetValue(resolvedVtexPath, out var gloveTier) ? gloveTier
                    : patchTiers.TryGetValue(resolvedVtexPath, out var patchTier) ? patchTier
                    : petTiers.TryGetValue(resolvedVtexPath, out var petTier) ? petTier
                    : keychainTiers.TryGetValue(resolvedVtexPath, out var keychainTier)
                        ? keychainTier
                    : stickerTiers.TryGetValue(resolvedVtexPath, out var stickerTier)
                        ? StickerTextureOptimization.ToSpec(stickerTier)
                    : null;
                manifestLines.Add(
                    JsonSerializer.Serialize(
                        new
                        {
                            src = pngPath,
                            dest = stagedPath,
                            encode,
                        },
                        manifestJsonOptions
                    )
                );
                encodeJobs.Add((resolvedVtexPath, stagedPath));
            }
            else if (File.Exists(exrPath))
            {
                PromoteTexture(ctx, resolvedVtexPath, exrPath, ".exr");
            }
        }

        if (encodeJobs.Count > 0)
        {
            var manifestPath = Path.Combine(Config.ItemGeneratorBuildDir, "webp-jobs.jsonl");
            File.WriteAllLines(manifestPath, manifestLines);
            RunEncodeWebpBatch(manifestPath, encodeJobs.Count);

            Parallel.ForEach(
                encodeJobs,
                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                job => PromoteTexture(ctx, job.ResolvedVtexPath, job.StagedPath, ".webp")
            );
        }

        Log($"Processed {FormatCount(pending.Count, "material texture")}.");
    }

    private static void TryReuseMaterialTexture(ItemGeneratorContext ctx, string vtexPath)
    {
        string resolved;
        try
        {
            resolved = MaterialPaths.ResolveMaterialResourcePath(ctx, vtexPath);
        }
        catch
        {
            return;
        }

        var dir = Path.Combine(Config.OutputDir, "textures");
        if (!Directory.Exists(dir))
            return;
        var baseName = Path.GetFileNameWithoutExtension(resolved);
        if (baseName.EndsWith(".vtex"))
            baseName = baseName[..^5];
        var matches = Directory
            .GetFiles(dir, $"{baseName}_????????.*")
            .Where(path => Path.GetExtension(path) is ".webp" or ".exr")
            .ToArray();
        if (matches.Length != 1)
            return;
        ctx.TextureFilenameByPath[resolved] = $"/textures/{Path.GetFileName(matches[0])}";
    }

    private static void PromoteTexture(
        ItemGeneratorContext ctx,
        string resolvedVtexPath,
        string srcPath,
        string extension
    )
    {
        var filename = MaterialPaths.GetTextureFilename(
            resolvedVtexPath,
            ContentVersion.HashFile(srcPath),
            extension
        );
        var outPath = Path.Combine(Config.OutputDir, "textures", filename);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.Move(srcPath, outPath, true);
        lock (ctx.TextureFilenameByPath)
            ctx.TextureFilenameByPath[resolvedVtexPath] = $"/textures/{filename}";
    }

    // Texture PNGs are encoded by scripts/item-generator-webp.ts in one batch. sharp is pinned to an
    // exact version in package.json so texture bytes — and the content hashes embedded in their
    // filenames — are reproducible across machines (the former cwebp dependency came from apt
    // and drifted). The script passes `exact` to preserve RGB under fully-transparent pixels,
    // which shader logic reads.
    private static void RunEncodeWebpBatch(string manifestPath, int totalJobs)
    {
        if (!NodeAvailable.Value)
            throw new InvalidOperationException(
                "node not found. Textures are encoded via scripts/item-generator-webp.ts (sharp). "
                    + "Install Node.js 20+ and run `npm install`."
            );

        var script = Path.Combine(Config.ScriptsDir, "item-generator-webp.ts");
        var info = new ProcessStartInfo("node")
        {
            ArgumentList = { "--import", "tsx", script, manifestPath },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        // sharp finishes encodes on the libuv pool; the default of 4 threads would bottleneck.
        info.Environment["UV_THREADPOOL_SIZE"] = Math.Max(4, Environment.ProcessorCount).ToString();

        using var p = Process.Start(info);
        var stderrTask = p!.StandardError.ReadToEndAsync();
        var processed = 0;
        var lastMilestone = 0;
        string? line;
        while ((line = p.StandardOutput.ReadLine()) != null)
        {
            if (line.StartsWith("done ", StringComparison.Ordinal))
                LogProgress(ref processed, ref lastMilestone, totalJobs);
        }
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException(
                $"item-generator-webp.ts failed (exit {p.ExitCode}): {stderrTask.Result}"
            );
    }

    private static void WriteMaterialMetadata(ItemGeneratorContext ctx)
    {
        // When cycleMembers is given (canonical pass over a cyclic group), references into the
        // group resolve to a stable placeholder derived from the source path instead of the final
        // filename, which doesn't exist yet. The placeholder never reaches an output file: it
        // only feeds the group's hash, and the final pass resolves every name for real.
        string? ResolveCompositeMaterial(string path, HashSet<string>? cycleMembers = null)
        {
            try
            {
                var resolved = MaterialPaths.ResolveMaterialResourcePath(ctx, path);
                if (cycleMembers != null && cycleMembers.Contains(resolved))
                    return $"cycle:{resolved}";
                return ctx.CompositeMaterialFilenameByPath.TryGetValue(resolved, out var filename)
                    ? $"/materials/{filename}"
                    : null;
            }
            catch
            {
                return null;
            }
        }

        string? ResolveVmat(string path, HashSet<string>? cycleMembers = null)
        {
            try
            {
                var resolved = MaterialPaths.ResolveMaterialResourcePath(ctx, path);
                if (cycleMembers != null && cycleMembers.Contains(resolved))
                    return $"cycle:{resolved}";
                return ctx.MaterialFilenameByPath.TryGetValue(resolved, out var filename)
                    ? $"/materials/{filename}"
                    : null;
            }
            catch
            {
                return null;
            }
        }

        string? ResolveTexture(string path)
        {
            try
            {
                var resolved = MaterialPaths.ResolveMaterialResourcePath(ctx, path);
                return ctx.TextureFilenameByPath.TryGetValue(resolved, out var value)
                    ? value
                    : null;
            }
            catch
            {
                return null;
            }
        }

        byte[] SerializeMaterial(object data, HashSet<string>? cycleMembers)
        {
            var patched = MaterialPaths.PatchMaterialResourceReferences(
                data,
                path => ResolveCompositeMaterial(path, cycleMembers),
                path => ResolveVmat(path, cycleMembers),
                ResolveTexture
            );
            return JsonSerializer.SerializeToUtf8Bytes(patched);
        }

        string GetMaterialFilename(string path, bool isComposite, string version) =>
            isComposite
                ? MaterialPaths.GetCompositeMaterialFilename(path, version)
                : MaterialPaths.GetVmatFilename(path, version);

        void AssignFilename(string path, bool isComposite, string filename)
        {
            if (isComposite)
                ctx.CompositeMaterialFilenameByPath[path] = filename;
            else
                ctx.MaterialFilenameByPath[path] = filename;
            RecordMaterialRename(ctx, path, isComposite, filename);
        }

        void WriteMaterialFile(string filename, byte[] jsonBytes, object? data)
        {
            AssertMaterialReferencesRewritten(
                System.Text.Encoding.UTF8.GetString(jsonBytes),
                filename
            );
            AssertTextureReferencingPropertiesKnown(data, filename);
            var outPath = Path.Combine(Config.OutputDir, "materials", filename);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllBytes(outPath, jsonBytes);
        }

        // Material JSONs embed the filenames of the materials they reference, so content-hashed
        // names must be assigned bottom-up: dependencies first, then their referrers.
        var dataByPath = new Dictionary<string, object?>();
        foreach (var (path, data) in ctx.CompositeMaterialDataByPath)
            dataByPath[path] = data;
        foreach (var (path, data) in ctx.MaterialDataByPath)
            dataByPath[path] = data;

        var dependencies = new Dictionary<string, List<string>>();
        foreach (var (path, data) in dataByPath)
        {
            var refs = new HashSet<string>();
            CollectMaterialResourceRefs(data, refs);
            var resolved = new List<string>();
            foreach (var reference in refs)
            {
                try
                {
                    var resolvedRef = MaterialPaths.ResolveMaterialResourcePath(ctx, reference);
                    if (dataByPath.ContainsKey(resolvedRef))
                        resolved.Add(resolvedRef);
                }
                catch { }
            }
            dependencies[path] = resolved;
        }

        foreach (
            var component in StronglyConnectedComponents(dataByPath.Keys.ToList(), dependencies)
        )
        {
            if (component.Count == 1 && !dependencies[component[0]].Contains(component[0]))
            {
                var path = component[0];
                var isComposite = ctx.CompositeMaterialDataByPath.ContainsKey(path);
                var data = dataByPath[path];

                if (data == null)
                {
                    // No extractable content (missing or unparseable VPK entry): keep a
                    // deterministic sentinel name so references remain rewritable; no file is
                    // written (same dangling-reference behavior as the CRC-named pipeline).
                    AssignFilename(
                        path,
                        isComposite,
                        GetMaterialFilename(path, isComposite, "00000000")
                    );
                    continue;
                }

                var jsonBytes = SerializeMaterial(data, null);
                var filename = GetMaterialFilename(
                    path,
                    isComposite,
                    ContentVersion.HashBytes(jsonBytes)
                );
                AssignFilename(path, isComposite, filename);
                WriteMaterialFile(filename, jsonBytes, data);
                continue;
            }

            // Cyclic group (e.g. smg_mp9.vmat <-> smg_mp9_composite_inputs.vmat in CS2 data):
            // members embed each other's filenames, so no member can be named from its final
            // bytes. Instead the group shares one token — like paint wear sets and model pairs —
            // hashed from each member's canonical form. Any change to any member (or to an
            // external dependency's name) changes the token and renames the whole group.
            var members = new HashSet<string>(component);
            var token = ContentVersion.Combine(
                component.Select(path =>
                    ContentVersion.HashBytesFull(SerializeMaterial(dataByPath[path]!, members))
                )
            );

            var assigned = new HashSet<string>();
            foreach (var path in component)
            {
                var isComposite = ctx.CompositeMaterialDataByPath.ContainsKey(path);
                var filename = GetMaterialFilename(path, isComposite, token);
                if (!assigned.Add(filename))
                    throw new InvalidOperationException(
                        $"Filename collision inside material cycle: '{filename}' ({string.Join(", ", component)})"
                    );
                AssignFilename(path, isComposite, filename);
            }

            foreach (var path in component)
            {
                var isComposite = ctx.CompositeMaterialDataByPath.ContainsKey(path);
                var filename = isComposite
                    ? ctx.CompositeMaterialFilenameByPath[path]
                    : ctx.MaterialFilenameByPath[path];
                WriteMaterialFile(
                    filename,
                    SerializeMaterial(dataByPath[path]!, null),
                    dataByPath[path]
                );
            }
        }
    }

    // Items reference materials by their provisional CRC-based names (see
    // MaterialPaths.GetIndexed*Filename); record the mapping to the final content-hashed name.
    private static void RecordMaterialRename(
        ItemGeneratorContext ctx,
        string path,
        bool isComposite,
        string filename
    )
    {
        try
        {
            var provisional = isComposite
                ? MaterialPaths.GetIndexedCompositeMaterialFilename(ctx, path)
                : MaterialPaths.GetIndexedVmatFilename(ctx, path);
            if (provisional != filename)
                ctx.AssetRenames[$"/materials/{provisional}"] = $"/materials/{filename}";
        }
        catch { }
    }

    private static void CollectMaterialResourceRefs(object? value, HashSet<string> refs)
    {
        if (value is string str)
        {
            var normalized = MaterialPaths.NormalizeMaterialResourcePath(str);
            if (normalized.EndsWith(".vcompmat") || normalized.EndsWith(".vmat"))
                refs.Add(normalized);
        }
        else if (value is List<object?> list)
        {
            foreach (var entry in list)
                CollectMaterialResourceRefs(entry, refs);
        }
        else if (value is Dictionary<string, object?> dict)
        {
            foreach (var entry in dict.Values)
                CollectMaterialResourceRefs(entry, refs);
        }
    }

    // Tarjan's algorithm. Emits strongly connected components dependencies-first (each component
    // is emitted only after every component it depends on), which is exactly the order
    // WriteMaterialMetadata needs to assign names bottom-up.
    private static List<List<string>> StronglyConnectedComponents(
        IReadOnlyCollection<string> nodes,
        Dictionary<string, List<string>> dependencies
    )
    {
        var index = 0;
        var indices = new Dictionary<string, int>();
        var lowlinks = new Dictionary<string, int>();
        var onStack = new HashSet<string>();
        var stack = new Stack<string>();
        var result = new List<List<string>>();

        void StrongConnect(string node)
        {
            indices[node] = lowlinks[node] = index++;
            stack.Push(node);
            onStack.Add(node);

            foreach (var dep in dependencies[node])
            {
                if (!indices.ContainsKey(dep))
                {
                    StrongConnect(dep);
                    lowlinks[node] = Math.Min(lowlinks[node], lowlinks[dep]);
                }
                else if (onStack.Contains(dep))
                {
                    lowlinks[node] = Math.Min(lowlinks[node], indices[dep]);
                }
            }

            if (lowlinks[node] == indices[node])
            {
                var component = new List<string>();
                string member;
                do
                {
                    member = stack.Pop();
                    onStack.Remove(member);
                    component.Add(member);
                } while (member != node);
                result.Add(component);
            }
        }

        foreach (var node in nodes)
            if (!indices.ContainsKey(node))
                StrongConnect(node);

        return result;
    }

    private static void AddTextureToProcess(ItemGeneratorContext ctx, string vtexPath)
    {
        try
        {
            var resolved = MaterialPaths.ResolveMaterialResourcePath(ctx, vtexPath);
            ctx.TexturesToProcess.Add(MaterialPaths.NormalizeMaterialResourcePath(resolved));
        }
        catch { }
    }

    private static void UpdateModelAssetReferences(
        ItemGeneratorContext ctx,
        PendingModelTask model,
        string playerModel,
        string modelData
    )
    {
        foreach (var item in ctx.Items.Values)
        {
            if (item.ModelPath == model.PlayerModel)
                item.ModelPath = playerModel;
        }
        model.PlayerModel = playerModel;
        model.ModelData = modelData;
    }

    private static async Task EnsureAssetPackages(ItemGeneratorContext ctx, List<string> vpkPaths)
    {
        var vpks = new HashSet<string>();
        foreach (var vpkPath in vpkPaths)
        {
            // 0x7FFF marks entries inlined in pak01_dir.vpk; there is no archive to fetch.
            if (
                ctx.VpkIndex.TryGetValue(vpkPath, out var entry)
                && int.TryParse(entry.Fnumber, out var fnumber)
                && fnumber != 0x7FFF
            )
                vpks.Add(Config.GetArchiveDepotPath(fnumber));
        }
        if (vpks.Count == 0)
            return;
        await Depot.DepotDownloaderService.DownloadFiles([.. vpks], Config.WorkdirDir);
    }

    // Geometry is exported uncompressed. We shell out to scripts/item-generator-glb.ts (gltf-transform
    // + the meshoptimizer codec) to add EXT_meshopt_compression. The codec is fully reversible, so
    // this only shrinks the file — meshes, nodes, skins, accessors, and float precision are left
    // bit-identical. One tsx process handles each model; they run in parallel.
    private static readonly Lazy<bool> NodeAvailable = new(() =>
    {
        try
        {
            using var p = Process.Start(
                new ProcessStartInfo("node")
                {
                    ArgumentList = { "--version" },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                }
            );
            p!.WaitForExit();
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    });

    // The flags item-generator-glb.ts takes for this model; see that file. Most models take none.
    private static List<string> GetGlbFlags(ItemGeneratorContext ctx, string vpkPath)
    {
        var flags = new List<string>();
        if (ctx.ModelKeepMeshes.TryGetValue(vpkPath, out var keepMeshes))
            flags.Add($"--keep-meshes={string.Join(",", keepMeshes)}");
        if (ctx.PetPoseSequences.TryGetValue(vpkPath, out var poseSequences))
            flags.Add($"--pose-sequences={string.Join(",", poseSequences)}");
        if (ctx.PetPosePaths.TryGetValue(vpkPath, out var posePath))
            flags.Add($"--pose={posePath}");
        return flags;
    }

    private static async Task OptimizeGlbsMeshopt(
        IReadOnlyList<(string GlbPath, List<string> Flags)> glbPaths
    )
    {
        if (glbPaths.Count == 0)
            return;
        if (!NodeAvailable.Value)
            throw new InvalidOperationException(
                "node not found. GLB geometry is compressed with EXT_meshopt_compression via "
                    + "scripts/item-generator-glb.ts (gltf-transform + meshoptimizer). Install Node.js 20+ "
                    + "and run `npm install`."
            );

        Log($"Compressing {FormatCount(glbPaths.Count, "model")} with EXT_meshopt_compression...");
        var script = Path.Combine(Config.ScriptsDir, "item-generator-glb.ts");
        var semaphore = new SemaphoreSlim(Config.ExternalConcurrency);
        var compressed = 0;
        var lastMilestone = 0;
        await Task.WhenAll(
            glbPaths.Select(async glb =>
            {
                await semaphore.WaitAsync();
                try
                {
                    await OptimizeGlbMeshopt(script, glb.GlbPath, glb.Flags);
                }
                finally
                {
                    semaphore.Release();
                    LogProgress(ref compressed, ref lastMilestone, glbPaths.Count);
                }
            })
        );
    }

    private static async Task OptimizeGlbMeshopt(string script, string glbPath, List<string> flags)
    {
        var startInfo = new ProcessStartInfo("node")
        {
            ArgumentList = { "--import", "tsx", script, glbPath },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var flag in flags)
            startInfo.ArgumentList.Add(flag);
        using var p = Process.Start(startInfo);
        var err = await p!.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
            throw new InvalidOperationException(
                $"item-generator-glb.ts failed for {glbPath} (exit {p.ExitCode}): {err}"
            );
    }

    private static bool ConvertToWebp(string srcPath, string outPath)
    {
        if (!File.Exists(srcPath))
            return false;
        using var bitmap = SKBitmap.Decode(srcPath);
        if (bitmap == null)
            return false;
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Webp, Config.WebpQuality);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        using var stream = File.Create(outPath);
        data.SaveTo(stream);
        return true;
    }

    private static bool ConvertSvgToWebp(string srcPath, string outPath)
    {
        if (!File.Exists(srcPath))
            return false;
        // SVG rendering requires Svg.Skia package. For collection icons that are SVG,
        // we use VRF's built-in SVG decompilation which already outputs PNG.
        // If the decompiled output is a PNG next to the SVG, use that instead.
        var pngPath = Path.ChangeExtension(srcPath, ".png");
        if (File.Exists(pngPath))
            return ConvertToWebp(pngPath, outPath);

        // Fallback: copy SVG as-is (won't be webp, but preserves the asset)
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.Copy(srcPath, outPath, true);
        return true;
    }

    // Exported models must not carry real textures. Downscale every embedded image to a tiny
    // 4x4 WebP stub while leaving geometry, the material graph, and all texture/sampler wiring
    // intact. Each stub keeps its source's representative color, so material slots still point
    // at a plausible placeholder. This drops a weapon model from ~77 MB to ~1 MB.
    private static void StubModelTextures(string glbPath)
    {
        var model = ModelRoot.Load(glbPath);
        if (model.LogicalImages.Count == 0)
            return;

        foreach (var image in model.LogicalImages)
        {
            var stub = DownscaleToPlaceholderWebp(image.Content.Content.ToArray());
            if (stub != null)
                image.Content = new SharpGLTF.Memory.MemoryImage(stub);
        }

        model.SaveGLB(glbPath);
    }

    private static byte[]? DownscaleToPlaceholderWebp(byte[] source)
    {
        using var bitmap = SKBitmap.Decode(source);
        if (bitmap == null)
            return null;

        // Opaque target so the encoder emits a plain RGB (lossy VP8) WebP, like the reference.
        var info = new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var resized = new SKBitmap(info);
        if (
            !bitmap.ScalePixels(
                resized,
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)
            )
        )
            return null;

        using var image = SKImage.FromBitmap(resized);
        using var data = image.Encode(SKEncodedImageFormat.Webp, Config.WebpQuality);
        return data?.ToArray();
    }

    private static readonly Lazy<byte[]> PlaceholderTexturePng = new(() =>
    {
        using var bitmap = new SKBitmap(4, 4, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    });

    // VRF's GltfModelExporter occasionally references a satellite texture in the exported GLB JSON
    // (seen with TGA-sourced ORM packs) without writing the .png file. Those images are downscaled
    // to 4x4 stubs in StubModelTextures anyway — the real textures ship via the material pipeline —
    // so a missing one must not abort ModelRoot.Load. Write a placeholder for any referenced-but-
    // missing satellite so the GLB resolves; it gets stubbed like every other embedded image.
    private static void EnsureGlbSatelliteTextures(string glbPath)
    {
        var dir = Path.GetDirectoryName(glbPath)!;
        var bytes = File.ReadAllBytes(glbPath);
        // GLB: 12-byte header, then chunks [length u32][type u32][data]; the first chunk is JSON.
        if (bytes.Length < 20)
            return;
        var jsonLength = (int)BitConverter.ToUInt32(bytes, 12);
        if (20 + jsonLength > bytes.Length)
            return;

        var json = System.Text.Encoding.UTF8.GetString(bytes, 20, jsonLength);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("images", out var images))
            return;

        foreach (var image in images.EnumerateArray())
        {
            if (!image.TryGetProperty("uri", out var uriProp))
                continue;
            var uri = uriProp.GetString();
            if (string.IsNullOrEmpty(uri) || uri.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var path = Path.Combine(dir, Uri.UnescapeDataString(uri));
            if (File.Exists(path))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, PlaceholderTexturePng.Value);
            Log($"  wrote placeholder for missing satellite texture {uri}");
        }
    }

    private static void PatchGlbAssets(ItemGeneratorContext ctx, string glbPath)
    {
        var model = ModelRoot.Load(glbPath);
        var patched = false;
        foreach (var material in model.LogicalMaterials)
        {
            if (material.Extras is not JsonObject extrasObj)
                continue;
            if (
                !extrasObj.TryGetPropertyValue("vmat", out var vmatNode)
                || vmatNode is not JsonObject vmatObj
            )
                continue;
            if (!vmatObj.TryGetPropertyValue("Name", out var nameNode) || nameNode == null)
                continue;
            var vmatPath = nameNode.GetValue<string>().Replace('\\', '/');
            if (!ctx.MaterialFilenameByPath.TryGetValue(vmatPath, out var filename))
                continue;
            var matName = Path.GetFileNameWithoutExtension(
                Path.GetFileNameWithoutExtension(filename)
            );
            material.Name = matName;
            patched = true;
        }
        if (patched)
            model.SaveGLB(glbPath);
    }

    private static void AssertMaterialReferencesRewritten(string json, string filename)
    {
        var match = UnrewrittenRefRegex().Match(json);
        if (match.Success)
            throw new InvalidOperationException(
                $"Unrewritten material reference '{match.Value}' found in '{filename}'."
            );
    }

    // Every material parameter that points at a texture must be a known one (see
    // MaterialTextureProperties.Known). A parameter names its texture in one of two shapes: an
    // `m_textureParams` entry (name in `m_name`, texture in `m_pValue`) or a composite loose
    // variable (name in `m_strName`, texture in `m_strTextureRuntimeResourcePath`). This fails on a
    // texture-bearing parameter whose name is unknown, and on any texture reference it cannot
    // attribute to a parameter name at all — so a new CS2 shape stops the build rather than shipping
    // an unrecognized reference. Validates the raw (pre-patch) data, where textures are `.vtex`.
    private static void AssertTextureReferencingPropertiesKnown(object? data, string filename)
    {
        var unknown = new SortedSet<string>(StringComparer.Ordinal);
        var unattributed = new SortedSet<string>(StringComparer.Ordinal);
        CollectUnknownTextureProperties(data, unknown, unattributed);
        if (unknown.Count == 0 && unattributed.Count == 0)
            return;

        var problems = new List<string>();
        if (unknown.Count > 0)
            problems.Add($"unknown parameter(s): {string.Join(", ", unknown)}");
        if (unattributed.Count > 0)
            problems.Add(
                $"texture reference(s) with no parameter name under: {string.Join(", ", unattributed)}"
            );
        throw new InvalidOperationException(
            $"Unrecognized texture reference in '{filename}' ({string.Join("; ", problems)}). "
                + "Confirm the parameter in fresh game data, then add it to MaterialTextureProperties.Known."
        );
    }

    // Records every texture-referencing parameter whose name is unknown, plus any texture reference
    // carrying no parameter name at all (neither `m_name` nor `m_strName`, or a bare `.vtex` string
    // sitting directly in an array). A texture reference is a `.vtex` value under any key other than
    // those two name keys.
    private static void CollectUnknownTextureProperties(
        object? value,
        ISet<string> unknown,
        ISet<string> unattributed
    )
    {
        if (value is Dictionary<string, object?> dict)
        {
            var name =
                dict.TryGetValue("m_name", out var mName) && mName is string n1 && n1.Length > 0
                    ? n1
                : dict.TryGetValue("m_strName", out var mStrName)
                && mStrName is string n2
                && n2.Length > 0
                    ? n2
                : null;

            foreach (var (key, entry) in dict)
            {
                if (key is "m_name" or "m_strName" || !IsTextureReference(entry))
                    continue;
                if (name == null)
                    unattributed.Add($"'{key}'");
                else if (!MaterialTextureProperties.Known.Contains(name))
                    unknown.Add(name);
            }

            foreach (var entry in dict.Values)
                CollectUnknownTextureProperties(entry, unknown, unattributed);
        }
        else if (value is List<object?> list)
        {
            foreach (var entry in list)
            {
                if (IsTextureReference(entry))
                    unattributed.Add("array element");
                CollectUnknownTextureProperties(entry, unknown, unattributed);
            }
        }
    }

    private static bool IsTextureReference(object? value) =>
        value is string str
        && MaterialPaths
            .NormalizeMaterialResourcePath(str)
            .EndsWith(".vtex", StringComparison.OrdinalIgnoreCase);

    private static bool ColorizeGraffitiImage(string srcPath, string hexColor, string outPath)
    {
        if (!File.Exists(srcPath))
            return false;

        var colorR = Convert.ToByte(hexColor.Substring(1, 2), 16) / 255.0f;
        var colorG = Convert.ToByte(hexColor.Substring(3, 2), 16) / 255.0f;
        var colorB = Convert.ToByte(hexColor.Substring(5, 2), 16) / 255.0f;

        using var bitmap = SKBitmap.Decode(srcPath);
        if (bitmap == null)
            return false;

        var output = new SKBitmap(
            bitmap.Width,
            bitmap.Height,
            SKColorType.Rgba8888,
            SKAlphaType.Premul
        );
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                var gray =
                    0.2126f * (pixel.Red / 255f)
                    + 0.7152f * (pixel.Green / 255f)
                    + 0.0722f * (pixel.Blue / 255f);
                output.SetPixel(
                    x,
                    y,
                    new SKColor(
                        (byte)(gray * colorR * 255),
                        (byte)(gray * colorG * 255),
                        (byte)(gray * colorB * 255),
                        pixel.Alpha
                    )
                );
            }
        }

        using var image = SKImage.FromBitmap(output);
        using var data = image.Encode(SKEncodedImageFormat.Webp, Config.WebpQuality);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        using var stream = File.Create(outPath);
        data.SaveTo(stream);
        output.Dispose();
        return true;
    }
}
