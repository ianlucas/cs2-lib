/*---------------------------------------------------------------------------------------------
 *  Copyright (c) Ian Lucas. All rights reserved.
 *  Licensed under the MIT License. See License.txt in the project root for license information.
 *--------------------------------------------------------------------------------------------*/

/**
 * Shrinks a published WebP, or the WebPs a published .glb embeds, so that no side is larger than a
 * cap. Used by item-generator-512.ts to make the `512/` and `256/` copies of `textures/` and of the agents
 * in `models/`.
 *
 * - Each channel is area-averaged on its own. The image is decoded to raw pixels first, because
 *   sharp's own resize premultiplies RGB by alpha, and shaders read the RGB under transparent
 *   pixels. An area average also keeps each value inside the range its source pixels had, so masks
 *   and packed data planes stay valid.
 * - The encode is lossless with `exact`, as the default texture path is.
 * - An image no larger than the cap is returned as it is, byte for byte.
 * - In a .glb, only the image bytes change. Every other byte of the binary chunk, the meshopt
 *   compressed geometry included, is copied as it is, so the mesh is identical to the original.
 */

import sharp from "sharp";
import { areaDownscale } from "./item-generator-area-downscale.js";

const LOSSLESS = { lossless: true, exact: true } as const;

/** The size `width` x `height` takes when its longer side is capped at `size`, aspect kept. */
export function cappedSize(width: number, height: number, size: number): { width: number; height: number } {
    const scale = size / Math.max(width, height);
    if (scale >= 1) return { width, height };
    return {
        width: Math.max(1, Math.round(width * scale)),
        height: Math.max(1, Math.round(height * scale))
    };
}

/** Returns `bytes`, an image sharp can decode, re-encoded as a WebP whose longer side is at most `size`. */
export async function shrinkImage(bytes: Uint8Array, size: number): Promise<Uint8Array> {
    const meta = await sharp(bytes).metadata();
    if (meta.width === undefined || meta.height === undefined) throw new Error("shrink: image has no size");
    const target = cappedSize(meta.width, meta.height, size);
    if (target.width === meta.width && target.height === meta.height) return bytes;
    const channels = meta.hasAlpha === true ? 4 : 3;
    const raw =
        channels === 4
            ? await sharp(bytes).ensureAlpha().raw().toBuffer()
            : await sharp(bytes).removeAlpha().raw().toBuffer();
    const data = areaDownscale(raw, meta.width, meta.height, target.width, target.height, channels);
    return new Uint8Array(
        await sharp(data, { raw: { width: target.width, height: target.height, channels } })
            .webp(LOSSLESS)
            .toBuffer()
    );
}

const GLB_MAGIC = 0x46546c67;
const CHUNK_JSON = 0x4e4f534a;
const CHUNK_BIN = 0x004e4942;

interface GltfBufferView {
    buffer: number;
    byteOffset?: number;
    byteLength: number;
    extensions?: { EXT_meshopt_compression?: { buffer: number; byteOffset?: number; byteLength: number } };
}

interface Gltf {
    buffers?: { uri?: string; byteLength: number }[];
    bufferViews?: GltfBufferView[];
    images?: { bufferView?: number; uri?: string }[];
}

const pad4 = (n: number): number => (n + 3) & ~3;

/** Splits a .glb into its JSON and its binary chunk. */
export function readGlb(glb: Uint8Array): { json: Gltf; bin: Uint8Array } {
    const view = new DataView(glb.buffer, glb.byteOffset, glb.byteLength);
    if (view.getUint32(0, true) !== GLB_MAGIC) throw new Error("shrink: not a .glb");
    let at = 12;
    let json: Gltf | undefined;
    let bin: Uint8Array = new Uint8Array(0);
    while (at < glb.byteLength) {
        const length = view.getUint32(at, true);
        const type = view.getUint32(at + 4, true);
        const chunk = glb.subarray(at + 8, at + 8 + length);
        if (type === CHUNK_JSON) json = JSON.parse(new TextDecoder().decode(chunk));
        else if (type === CHUNK_BIN) bin = chunk;
        at += 8 + length;
    }
    if (json === undefined) throw new Error("shrink: .glb has no JSON chunk");
    return { json, bin };
}

function writeGlb(json: Gltf, bin: Uint8Array): Uint8Array {
    const text = new TextEncoder().encode(JSON.stringify(json));
    const jsonLength = pad4(text.byteLength);
    const binLength = pad4(bin.byteLength);
    const total = 12 + 8 + jsonLength + (bin.byteLength > 0 ? 8 + binLength : 0);
    const out = new Uint8Array(total);
    const view = new DataView(out.buffer);
    view.setUint32(0, GLB_MAGIC, true);
    view.setUint32(4, 2, true);
    view.setUint32(8, total, true);
    view.setUint32(12, jsonLength, true);
    view.setUint32(16, CHUNK_JSON, true);
    out.set(text, 20);
    out.fill(0x20, 20 + text.byteLength, 20 + jsonLength);
    if (bin.byteLength > 0) {
        const at = 20 + jsonLength;
        view.setUint32(at, binLength, true);
        view.setUint32(at + 4, CHUNK_BIN, true);
        out.set(bin, at + 8);
    }
    return out;
}

/**
 * Returns `glb` with every embedded image larger than `size` shrunk by {@link shrinkImage}. The
 * binary chunk keeps its layout: each image's range is replaced and every later range moves by a
 * multiple of 4, so the alignment of everything after it stays the same. Returns `glb` itself when
 * no image is larger than `size`.
 */
export async function shrinkGlbImages(glb: Uint8Array, size: number): Promise<Uint8Array> {
    const { json, bin } = readGlb(glb);
    const views = json.bufferViews ?? [];
    // The binary chunk is buffer 0, the one with no URI.
    if ((json.buffers?.length ?? 0) === 0 || json.buffers![0]!.uri !== undefined) return glb;

    const replaced = new Map<number, Uint8Array>();
    for (const image of json.images ?? []) {
        if (image.bufferView === undefined || replaced.has(image.bufferView)) continue;
        const view = views[image.bufferView]!;
        if (view.buffer !== 0) throw new Error("shrink: an image is outside the binary chunk");
        const start = view.byteOffset ?? 0;
        const bytes = bin.subarray(start, start + view.byteLength);
        const shrunk = await shrinkImage(bytes, size);
        if (shrunk !== bytes) replaced.set(image.bufferView, shrunk);
    }
    if (replaced.size === 0) return glb;

    // Each replaced range, as it is in the old chunk, padded to 4, in order.
    const ranges = [...replaced]
        .map(([index, bytes]) => {
            const start = views[index]!.byteOffset ?? 0;
            return { index, start, end: start + pad4(views[index]!.byteLength), bytes };
        })
        .sort((a, b) => a.start - b.start);
    if (ranges.some(({ start }) => start % 4 !== 0)) throw new Error("shrink: an image is not 4-byte aligned");

    // Nothing else may start inside a replaced range, its padding included.
    const starts: number[] = [];
    views.forEach((view, index) => {
        if (view.buffer === 0 && !replaced.has(index)) starts.push(view.byteOffset ?? 0);
        const meshopt = view.extensions?.EXT_meshopt_compression;
        if (meshopt !== undefined && meshopt.buffer === 0) starts.push(meshopt.byteOffset ?? 0);
    });
    for (const range of ranges) {
        if (starts.some((s) => s >= range.start && s < range.end))
            throw new Error("shrink: another buffer view starts inside an image");
    }

    /** Where an offset of the old chunk, outside every replaced range, is in the new one. */
    const moved = (offset: number): number => {
        let shift = 0;
        for (const range of ranges) {
            if (range.start >= offset) break;
            shift += pad4(range.bytes.byteLength) - (range.end - range.start);
        }
        return offset + shift;
    };

    const parts: Uint8Array[] = [];
    let at = 0;
    for (const range of ranges) {
        parts.push(bin.subarray(at, range.start));
        const padded = new Uint8Array(pad4(range.bytes.byteLength));
        padded.set(range.bytes);
        parts.push(padded);
        at = range.end;
    }
    parts.push(bin.subarray(at));
    const out = new Uint8Array(parts.reduce((sum, part) => sum + part.byteLength, 0));
    let write = 0;
    for (const part of parts) {
        out.set(part, write);
        write += part.byteLength;
    }

    views.forEach((view, index) => {
        const meshopt = view.extensions?.EXT_meshopt_compression;
        if (meshopt !== undefined && meshopt.buffer === 0) meshopt.byteOffset = moved(meshopt.byteOffset ?? 0);
        if (view.buffer !== 0) return;
        const bytes = replaced.get(index);
        if (bytes !== undefined) view.byteLength = bytes.byteLength;
        view.byteOffset = moved(view.byteOffset ?? 0);
    });
    json.buffers![0]!.byteLength = out.byteLength;
    return writeGlb(json, out);
}
