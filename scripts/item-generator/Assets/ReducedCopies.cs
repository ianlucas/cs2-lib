/*---------------------------------------------------------------------------------------------
 *  Copyright (c) Ian Lucas. All rights reserved.
 *  Licensed under the MIT License. See License.txt in the project root for license information.
 *--------------------------------------------------------------------------------------------*/

using System.Diagnostics;
using System.Text.Json;
using static ItemGenerator.Logging;

namespace ItemGenerator;

// The reduced copies: every published texture, and every agent's .glb, again under a folder named
// after each of Config.ReducedTextureSizes, with no texture side above it. They are for pages that never
// draw a texture larger than that, which then download no more than they draw.
//
//   textures/<name>        -> textures/512/<name>        -> textures/256/<name>
//   models/<agent>.glb     -> models/512/<agent>.glb     -> models/256/<agent>.glb
//
// Only the largest set is made from the published files. Each one after it is made from the set
// before, which decodes many times faster, so it adds little to a run.
//
// A copy keeps its source's name, so a consumer finds it by changing the folder alone. It is made
// from the published file, not from the source PNG, so one rule covers the textures and agents this
// run encoded and the ones it reused. scripts/item-generator-512.ts does the work; see it and
// scripts/item-generator-shrink.ts for how each file is shrunk. Only agents get a model copy,
// because only an agent embeds its textures: every other model ships 4x4 placeholders and loads its
// textures from `textures/`.
public static partial class AssetProcessor
{
    private static void PublishReducedCopies(ItemGeneratorContext ctx)
    {
        var agentModels = ctx
            .Items.Values.Where(item => item.Type == CS2ItemType.Agent && item.ModelPath != null)
            .Select(item => item.ModelPath!)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

        int? from = null;
        foreach (var size in Config.ReducedTextureSizes)
        {
            PublishReducedCopiesAt(size, from, agentModels);
            from = size;
        }
    }

    private static void PublishReducedCopiesAt(int size, int? from, List<string> agentModels)
    {
        var folder = size.ToString();
        var texturesDir = Path.Combine(Config.OutputDir, "textures");
        var modelsDir = Path.Combine(Config.OutputDir, "models");
        var textures = Directory.GetFiles(texturesDir).Select(Path.GetFileName).ToList();
        Log(
            $"Publishing {folder} copies of {FormatCount(textures.Count, "texture")} and {FormatCount(agentModels.Count, "agent")}..."
        );

        var specPath = Path.Combine(Config.ItemGeneratorBuildDir, $"reduced-{folder}.json");
        Directory.CreateDirectory(Config.ItemGeneratorBuildDir);
        File.WriteAllText(
            specPath,
            JsonSerializer.Serialize(
                new
                {
                    outputDir = Config.OutputDir,
                    size,
                    from = from?.ToString(),
                    agentModels,
                }
            )
        );
        RunReducedCopiesScript(specPath, textures.Count + agentModels.Count);

        // Every texture and agent must have its copy, or a consumer that swaps the folder would ask
        // for a file that is not there.
        var missing = textures
            .Where(name => !File.Exists(Path.Combine(texturesDir, folder, name!)))
            .Select(name => $"/textures/{name}")
            .Concat(
                agentModels.Where(model =>
                    !File.Exists(Path.Combine(modelsDir, folder, Path.GetFileName(model)))
                )
            )
            .ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"No {folder} copy of {FormatCount(missing.Count, "file")}: {string.Join(", ", missing.Take(10))}"
            );
    }

    private static void RunReducedCopiesScript(string specPath, int totalJobs)
    {
        if (!NodeAvailable.Value)
            throw new InvalidOperationException(
                "node not found. Reduced copies are made with scripts/item-generator-512.ts (sharp). "
                    + "Install Node.js 20+ and run `npm install`."
            );

        var script = Path.Combine(Config.ScriptsDir, "item-generator-512.ts");
        var info = new ProcessStartInfo("node")
        {
            ArgumentList = { "--import", "tsx", script, specPath },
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
                $"item-generator-512.ts failed (exit {p.ExitCode}): {stderrTask.Result}"
            );
    }
}
