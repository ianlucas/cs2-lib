/*---------------------------------------------------------------------------------------------
 *  Copyright (c) Ian Lucas. All rights reserved.
 *  Licensed under the MIT License. See License.txt in the project root for license information.
 *--------------------------------------------------------------------------------------------*/

/**
 * Makes the reduced copies of the published files, for pages that never draw a texture larger than
 * a size: `512/` and `256/`. Invoked once per size by the C# item-generator
 * (AssetProcessor.PublishReducedCopies) with a JSON spec, after every texture and model has its final
 * name. For `512/`:
 *
 * - `textures/<name>` -> `textures/512/<name>`: a WebP whose longer side is above 512 is shrunk
 *   (see item-generator-shrink.ts); any other file is copied as it is.
 * - `models/<agent>.glb` -> `models/512/<agent>.glb`: the embedded textures are shrunk the same
 *   way, and the mesh bytes stay identical. Only agents embed their textures, so only agents get a
 *   copy.
 *
 * A size may be made from the copies of a larger one, named by the spec's `from`, which decode many
 * times faster than the originals: `256/` is made from `512/`, whose sides are twice as long, so the
 * area average of the average is the area average of the original.
 *
 * A copy that already exists is kept: a file's name carries the hash of its bytes, so the same
 * name always means the same source.
 */

import { copyFile, mkdir, readdir, readFile, rename, stat, writeFile } from "node:fs/promises";
import { availableParallelism } from "node:os";
import { basename, extname, join } from "node:path";
import { shrinkGlbImages, shrinkImage } from "./item-generator-shrink.js";

interface Spec {
    /** The item-generator's output folder, the one holding `textures/` and `models/`. */
    outputDir: string;
    /** The longest side, in texels, of a texture in the copies, and the copies' folder name. */
    size: number;
    /** The folder of the copies these are made from, instead of the published files themselves. */
    from?: string;
    /** Each agent's `.glb`, as published: `/models/<name>.glb`. */
    agentModels: string[];
}

const specPath = process.argv[2];
if (specPath === undefined) {
    console.error("usage: tsx item-generator-512.ts <spec.json>");
    process.exit(1);
}

const spec: Spec = JSON.parse(await readFile(specPath, "utf8"));
const folder = String(spec.size);
const jobs: { src: string; dest: string; kind: "texture" | "model" }[] = [];

const texturesDir = join(spec.outputDir, "textures");
const modelsDir = join(spec.outputDir, "models");
const from = spec.from ?? "";
for (const entry of await readdir(join(texturesDir, from), { withFileTypes: true })) {
    if (!entry.isFile()) continue;
    jobs.push({
        src: join(texturesDir, from, entry.name),
        dest: join(texturesDir, folder, entry.name),
        kind: "texture"
    });
}
for (const model of new Set(spec.agentModels)) {
    const name = basename(model);
    jobs.push({ src: join(modelsDir, from, name), dest: join(modelsDir, folder, name), kind: "model" });
}

await mkdir(join(texturesDir, folder), { recursive: true });
await mkdir(join(modelsDir, folder), { recursive: true });

async function exists(path: string): Promise<boolean> {
    return stat(path).then(
        () => true,
        () => false
    );
}

let failed = 0;

async function run({ src, dest, kind }: (typeof jobs)[number]): Promise<void> {
    try {
        if (await exists(dest)) return;
        // Written aside and renamed into place, so a run cut short never leaves a partial copy that
        // the next run would keep.
        const partial = `${dest}.partial`;
        if (kind === "model") {
            await writeFile(partial, await shrinkGlbImages(new Uint8Array(await readFile(src)), spec.size));
        } else if (extname(src).toLowerCase() === ".webp") {
            await writeFile(partial, await shrinkImage(new Uint8Array(await readFile(src)), spec.size));
        } else {
            await copyFile(src, partial);
        }
        await rename(partial, dest);
        console.log(`done ${dest}`);
    } catch (error) {
        failed += 1;
        console.error(`error ${src}: ${error instanceof Error ? error.message : error}`);
    }
}

let next = 0;
await Promise.all(
    Array.from({ length: Math.min(Math.max(2, availableParallelism()), jobs.length) }, async () => {
        while (next < jobs.length) await run(jobs[next++]!);
    })
);

if (failed > 0) {
    console.error(`${failed} of ${jobs.length} ${folder} copies failed.`);
    process.exit(1);
}
