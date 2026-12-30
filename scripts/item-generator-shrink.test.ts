/*---------------------------------------------------------------------------------------------
 *  Copyright (c) Ian Lucas. All rights reserved.
 *  Licensed under the MIT License. See License.txt in the project root for license information.
 *--------------------------------------------------------------------------------------------*/

import { Document, NodeIO } from "@gltf-transform/core";
import { ALL_EXTENSIONS, EXTMeshoptCompression, EXTTextureWebP } from "@gltf-transform/extensions";
import { MeshoptDecoder, MeshoptEncoder } from "meshoptimizer";
import sharp from "sharp";
import { expect, test } from "vitest";
import { cappedSize, readGlb, shrinkGlbImages, shrinkImage } from "./item-generator-shrink.js";

const LOSSLESS = { lossless: true, exact: true } as const;

/** A WebP whose RGB is a gradient under a checkerboard of fully transparent and opaque blocks. */
async function packedWebp(width: number, height: number): Promise<Uint8Array> {
    const raw = Buffer.alloc(width * height * 4);
    for (let y = 0; y < height; y++) {
        for (let x = 0; x < width; x++) {
            const i = (y * width + x) * 4;
            raw[i] = (x * 255) / (width - 1);
            raw[i + 1] = (y * 255) / (height - 1);
            raw[i + 2] = 200;
            raw[i + 3] = ((x >> 4) + (y >> 4)) % 2 === 0 ? 0 : 255;
        }
    }
    return new Uint8Array(
        await sharp(raw, { raw: { width, height, channels: 4 } })
            .webp(LOSSLESS)
            .toBuffer()
    );
}

test("caps the longer side and keeps the aspect", () => {
    expect(cappedSize(2048, 2048, 512)).toEqual({ width: 512, height: 512 });
    expect(cappedSize(2048, 1024, 512)).toEqual({ width: 512, height: 256 });
    expect(cappedSize(512, 512, 512)).toEqual({ width: 512, height: 512 });
    expect(cappedSize(256, 64, 512)).toEqual({ width: 256, height: 64 });
});

test("returns an image no larger than the cap as it is", async () => {
    const webp = await packedWebp(512, 256);
    expect(await shrinkImage(webp, 512)).toBe(webp);
});

test("shrinks each channel on its own, keeping RGB under transparent pixels", async () => {
    const webp = await packedWebp(2048, 1024);
    const shrunk = await shrinkImage(webp, 512);
    const { data, info } = await sharp(shrunk).ensureAlpha().raw().toBuffer({ resolveWithObject: true });
    expect([info.width, info.height]).toEqual([512, 256]);
    // The first 4x4 block of texels averages to the top-left output texel. Its alpha is 0, and its
    // RGB is still the gradient, not premultiplied to black.
    expect(data[3]).toBe(0);
    expect(data[0]).toBeCloseTo((1.5 * 255) / 2047, -1);
    expect(data[2]).toBe(200);
    // A texel inside an opaque block stays opaque.
    const opaque = (2 * 512 + 6) * 4;
    expect(data[opaque + 3]).toBe(255);
    // The far corner keeps the gradient's end.
    expect(data[(255 * 512 + 511) * 4]).toBeGreaterThan(250);
});

/** A meshopt-compressed .glb with one mesh and two embedded WebPs, as an agent ships. */
async function agentGlb(): Promise<{ io: NodeIO; glb: Uint8Array }> {
    await MeshoptEncoder.ready;
    const document = new Document();
    const buffer = document.createBuffer();
    const positions = new Float32Array(300 * 3).map((_, i) => Math.sin(i) * 10);
    const position = document.createAccessor().setType("VEC3").setArray(positions).setBuffer(buffer);
    const material = document.createMaterial("body");
    material.setBaseColorTexture(
        document
            .createTexture("body_color")
            .setImage(await packedWebp(1024, 1024))
            .setMimeType("image/webp")
    );
    document
        .createTexture("eye")
        .setImage(await packedWebp(128, 128))
        .setMimeType("image/webp");
    const prim = document.createPrimitive().setAttribute("POSITION", position).setMaterial(material);
    document.createScene().addChild(document.createNode().setMesh(document.createMesh().addPrimitive(prim)));
    document.createExtension(EXTTextureWebP).setRequired(true);
    document
        .createExtension(EXTMeshoptCompression)
        .setRequired(true)
        .setEncoderOptions({ method: EXTMeshoptCompression.EncoderMethod.QUANTIZE });
    const io = new NodeIO()
        .registerExtensions(ALL_EXTENSIONS)
        .registerDependencies({ "meshopt.encoder": MeshoptEncoder, "meshopt.decoder": MeshoptDecoder });
    return { io, glb: await io.writeBinary(document) };
}

test("shrinks a .glb's images and leaves every other byte as it is", async () => {
    const { io, glb } = await agentGlb();
    const shrunk = await shrinkGlbImages(glb, 512);
    expect(shrunk.byteLength).toBeLessThan(glb.byteLength);

    // Every buffer view that is not an image holds the same bytes, the compressed mesh included.
    const before = readGlb(glb);
    const after = readGlb(shrunk);
    const images = new Set(before.json.images!.map((image) => image.bufferView));
    const bytesOf = (glbParts: typeof before, index: number): Uint8Array => {
        const view = glbParts.json.bufferViews![index]!;
        const meshopt = view.extensions?.EXT_meshopt_compression;
        const source = meshopt ?? view;
        if (source.buffer !== 0) return new Uint8Array(0);
        const start = source.byteOffset ?? 0;
        const length = meshopt !== undefined ? meshopt.byteLength : view.byteLength;
        return glbParts.bin.subarray(start, start + length);
    };
    let compared = 0;
    before.json.bufferViews!.forEach((_, index) => {
        if (images.has(index)) return;
        expect(bytesOf(after, index)).toEqual(bytesOf(before, index));
        compared++;
    });
    expect(compared).toBeGreaterThan(0);

    // The file still reads, with the same mesh and the images capped.
    const original = await io.readBinary(glb);
    const document = await io.readBinary(shrunk);
    const accessorsOf = (doc: Document) =>
        doc
            .getRoot()
            .listAccessors()
            .map((a) => Array.from(a.getArray()!));
    expect(accessorsOf(document)).toEqual(accessorsOf(original));
    const sizes = await Promise.all(
        document
            .getRoot()
            .listTextures()
            .map(async (texture) => {
                const meta = await sharp(texture.getImage()!).metadata();
                return [texture.getName(), meta.width, meta.height];
            })
    );
    expect(sizes).toEqual([
        ["body_color", 512, 512],
        ["eye", 128, 128]
    ]);
});

test("returns a .glb with no image above the cap as it is", async () => {
    const { glb } = await agentGlb();
    expect(await shrinkGlbImages(glb, 1024)).toBe(glb);
});

test("averages a copy of a copy as the original", async () => {
    const webp = await packedWebp(1024, 1024);
    const raw = async (bytes: Uint8Array) => sharp(bytes).ensureAlpha().raw().toBuffer();
    const direct = await raw(await shrinkImage(webp, 256));
    const chained = await raw(await shrinkImage(await shrinkImage(webp, 512), 256));
    expect(chained.length).toBe(direct.length);
    // Each step rounds, by half a value at most.
    for (let i = 0; i < direct.length; i++) expect(Math.abs(chained[i]! - direct[i]!)).toBeLessThanOrEqual(1);
});
