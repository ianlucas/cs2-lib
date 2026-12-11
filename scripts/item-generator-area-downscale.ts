/*---------------------------------------------------------------------------------------------
 *  Copyright (c) Ian Lucas. All rights reserved.
 *  Licensed under the MIT License. See License.txt in the project root for license information.
 *--------------------------------------------------------------------------------------------*/

/**
 * Area-average ("box") downscale of a single raw plane, srcW x srcH -> dstW x dstH, `channels` deep.
 * Unlike Lanczos this kernel has NO negative lobes, so a hard step edge (an alpha cut mask's 0/255
 * boundary) averages toward the mean with zero overshoot -- no ringing, no wear-boundary artifact
 * once a renderer upsamples for its bake. Separable (horizontal then vertical) with fractional edge
 * weights, so it is exact for the 2x case and correct for any ratio. Only downscales; never enlarges.
 */
export function areaDownscale(
    src: Buffer,
    srcW: number,
    srcH: number,
    dstW: number,
    dstH: number,
    channels: number
): Buffer {
    // `inLen`/`outLen` are the resampled axis in the input and output, `lines` counts the
    // perpendicular axis, and the two strides are the element step along each of those axes.
    const accumulate = (
        input: ArrayLike<number>,
        inLen: number,
        outLen: number,
        lines: number,
        strideAlong: number,
        stridePerp: number,
        write: (line: number, out: number, ch: number, value: number) => void
    ): void => {
        const scale = inLen / outLen;
        for (let o = 0; o < outLen; o++) {
            const start = o * scale;
            const end = start + scale;
            const i0 = Math.floor(start);
            const i1 = Math.min(inLen - 1, Math.ceil(end) - 1);
            for (let line = 0; line < lines; line++) {
                for (let c = 0; c < channels; c++) {
                    let acc = 0;
                    let wsum = 0;
                    for (let i = i0; i <= i1; i++) {
                        const w = Math.min(i + 1, end) - Math.max(i, start);
                        if (w <= 0) continue;
                        acc += input[line * stridePerp + i * strideAlong + c]! * w;
                        wsum += w;
                    }
                    write(line, o, c, wsum === 0 ? 0 : acc / wsum);
                }
            }
        }
    };
    // Horizontal pass: srcW -> dstW, keeping srcH rows. Store intermediate as Float32 for accuracy.
    const tmp = new Float32Array(dstW * srcH * channels);
    accumulate(src, srcW, dstW, srcH, channels, srcW * channels, (row, ox, c, v) => {
        tmp[(row * dstW + ox) * channels + c] = v;
    });
    // Vertical pass: srcH -> dstH over the dstW-wide intermediate, rounding to bytes.
    const out = Buffer.alloc(dstW * dstH * channels);
    accumulate(tmp, srcH, dstH, dstW, dstW * channels, channels, (col, oy, c, v) => {
        out[(oy * dstW + col) * channels + c] = Math.max(0, Math.min(255, Math.round(v)));
    });
    return out;
}
