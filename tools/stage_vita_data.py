"""Stage Unpacking data, Unity 2019.4.41f1 schema, and LZ4 texture_subst pack for PS Vita / Vita3K."""
import hashlib
import shutil
import subprocess
import sys
import time
from pathlib import Path
import numpy as np
import UnityPy


def _rgb24_chain_to_rgba8(raw: bytes, w: int, h: int, mips: int) -> bytes:
    out = bytearray()
    off = 0
    for m in range(mips):
        mw, mh = max(1, w >> m), max(1, h >> m)
        n = mw * mh
        chunk = np.frombuffer(raw, np.uint8, n * 3, off).reshape(n, 3)
        rgba = np.full((n, 4), 255, np.uint8)
        rgba[:, :3] = chunk
        out.extend(rgba.tobytes())
        off += n * 3
    return bytes(out)


def stage_files(src_data: Path, dst_data: Path, skip_streams: set):
    dst_data.mkdir(parents=True, exist_ok=True)
    skip_dirs = {'Managed', 'Plugins', 'StreamingAssets'}
    copied = 0
    skipped = 0
    for item in sorted(src_data.iterdir()):
        if item.name in skip_dirs:
            continue
        if item.is_file() and item.name.lower() in skip_streams:
            stale = dst_data / item.name
            if stale.exists():
                stale.unlink()
            skipped += 1
            continue
        dst = dst_data / item.name
        if item.is_dir():
            if dst.exists():
                shutil.rmtree(dst)
            shutil.copytree(item, dst)
            copied += 1
        elif item.is_file():
            if not dst.exists() or dst.stat().st_size != item.stat().st_size:
                shutil.copy2(item, dst)
            copied += 1
    print(f'Staged {copied} data entries into {dst_data} (omitted {skipped} LZ4-packed .resS stream files)')


def build_texpack(src_data: Path, radical_dir: Path, out_dir: Path) -> set:
    sys.path.insert(0, str(radical_dir / 'tools' / 'texture-subst'))
    import subst

    t0 = time.time()
    w = subst.Writer('unpacking', preswizzle_dxt=True, lz4=True)
    ALPHA8, RGB24, RGBA32, DXT1, DXT5 = 1, 3, 4, 10, 12
    stats = {
        'P8': [0, 0, 0], 'P8q': [0, 0, 0],
        'RGBA8': [0, 0, 0], 'A8': [0, 0, 0], 'DXT': [0, 0, 0],
        'skipped': 0,
    }

    files = sorted([p for p in src_data.iterdir()
                    if p.is_file() and p.stat().st_size > 64 and (p.suffix == '.assets' or p.name.startswith('level'))])
    for p in files:
        env = UnityPy.load(str(p))
        for obj in env.objects:
            if obj.type.name != 'Texture2D':
                continue
            t = obj.read_typetree()
            W, H, fmt = t['m_Width'], t['m_Height'], t['m_TextureFormat']
            mips = max(1, t.get('m_MipCount', 1))
            if max(W, H) > 4096 or W <= 0 or H <= 0 or t.get('m_IsReadable', False):
                stats['skipped'] += 1
                continue

            s = t['m_StreamData']
            st = s['size'] > 0
            if st:
                res_name = s['path'].split('/')[-1]
                with open(src_data / res_name, 'rb') as g:
                    g.seek(s['offset'])
                    raw = g.read(s['size'])
            else:
                raw = bytes(t['image data'])
            if not raw:
                stats['skipped'] += 1
                continue

            filt = t.get('m_TextureSettings', {}).get('m_FilterMode', 0)
            wrap = t.get('m_TextureSettings', {}).get('m_WrapU', 1)
            pot = subst.is_pow2(W) and subst.is_pow2(H)
            sha = hashlib.sha256(raw).digest()

            info = subst.AssetInfo(
                name=t['m_Name'], width=W, height=H, texture_format=fmt, mip_count=mips,
                complete_image_size=t['m_CompleteImageSize'],
                data_kind=subst.STREAM if st else subst.INLINE,
                stream_path=s['path'] if st else None,
                data_offset=s['offset'] if st else 0,
                data_size=len(raw), source_sha256=sha, readable=False
            )

            # 1. Point-filtered large RGBA32/RGB24 -> P8_ABGR paletted + LZ4.
            if fmt in (RGBA32, RGB24) and mips == 1 and W * H * 4 > 65536 and filt == 0 and (wrap == 1 or pot):
                if len(raw) < W * H * (4 if fmt == RGBA32 else 3):
                    stats['skipped'] += 1
                    continue
                if fmt == RGBA32:
                    a = np.frombuffer(raw, np.uint8, W * H * 4).reshape(H, W, 4)
                else:
                    a = np.full((H, W, 4), 255, np.uint8)
                    a[..., :3] = np.frombuffer(raw, np.uint8, W * H * 3).reshape(H, W, 3)

                u, inv, cnt = np.unique(a.view('<u4').ravel(), return_inverse=True, return_counts=True)
                if u.size > 256:
                    a2 = a.copy()
                    a2[a2[..., 3] == 0] = 0
                    u, inv, cnt = np.unique(a2.view('<u4').ravel(), return_inverse=True, return_counts=True)
                quant = False
                if u.size > 256:
                    pal, lut = subst._quantize_palette_rgba(u, u.view(np.uint8).reshape(-1, 4), cnt, 256)
                    inv = np.asarray(lut)[inv]
                    quant = True
                else:
                    pal = u
                pbuf = np.zeros(256, '<u4')
                pbuf[:len(pal)] = pal
                blob = pbuf.tobytes() + inv.reshape(H, W).astype(np.uint8).tobytes()
                w.add(p.name, obj.path_id, info, subst.P8_ABGR, W, H, 1, blob)
                key = 'P8q' if quant else 'P8'
                stats[key][0] += 1
                stats[key][1] += len(raw)
                stats[key][2] += len(blob)
                continue

            # 2. All remaining streamed (.resS) textures -> LZ4-compressed in native format so .resS can be omitted.
            if not st:
                stats['skipped'] += 1
                continue

            if fmt == ALPHA8:
                need = subst.chain_bytes(subst.A8, W, H, mips)
                if len(raw) >= need:
                    w.add(p.name, obj.path_id, info, subst.A8, W, H, mips, raw[:need])
                    stats['A8'][0] += 1; stats['A8'][1] += len(raw); stats['A8'][2] += need
                    continue
            elif fmt == RGBA32:
                need = subst.chain_bytes(subst.RGBA8, W, H, mips)
                if len(raw) >= need:
                    w.add(p.name, obj.path_id, info, subst.RGBA8, W, H, mips, raw[:need])
                    stats['RGBA8'][0] += 1; stats['RGBA8'][1] += len(raw); stats['RGBA8'][2] += need
                    continue
            elif fmt == RGB24:
                need_rgb = sum(max(1, W >> m) * max(1, H >> m) * 3 for m in range(mips))
                if len(raw) >= need_rgb:
                    blob = _rgb24_chain_to_rgba8(raw, W, H, mips)
                    w.add(p.name, obj.path_id, info, subst.RGBA8, W, H, mips, blob)
                    stats['RGBA8'][0] += 1; stats['RGBA8'][1] += len(raw); stats['RGBA8'][2] += len(blob)
                    continue
            elif fmt in (DXT1, DXT5):
                sfmt = subst.DXT1 if fmt == DXT1 else subst.DXT5
                need = subst.chain_bytes(sfmt, W, H, mips)
                if pot and len(raw) >= need:
                    w.add(p.name, obj.path_id, info, sfmt, W, H, mips, raw[:need])
                    stats['DXT'][0] += 1; stats['DXT'][1] += len(raw); stats['DXT'][2] += need
                    continue
                elif not pot and mips == 1:
                    # GXM block formats require power-of-two sides; store non-POT DXT as RGBA8 + LZ4.
                    img = obj.read().image.convert('RGBA')
                    arr = np.asarray(img, dtype=np.uint8)[::-1, :, :]
                    blob = np.ascontiguousarray(arr).tobytes()
                    w.add(p.name, obj.path_id, info, subst.RGBA8, W, H, 1, blob)
                    stats['RGBA8'][0] += 1; stats['RGBA8'][1] += len(raw); stats['RGBA8'][2] += len(blob)
                    continue

            stats['skipped'] += 1

    if out_dir.exists():
        shutil.rmtree(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    w.write(out_dir)
    man, _ = subst.verify_pack(out_dir / 'manifest.bin')
    manifest_sha = hashlib.sha256((out_dir / 'manifest.bin').read_bytes()).hexdigest()
    (out_dir.parent / 'radical-textures.required').write_text(manifest_sha + '\n', encoding='ascii')

    inv = subst.inventory(src_data)
    skip_streams = set(subst.skippable_streams(man, inv))
    saved_mb = sum(p.stat().st_size for p in src_data.iterdir()
                   if p.is_file() and p.name.lower() in skip_streams) / (1024 * 1024)
    pack_mb = sum(f.stat().st_size for f in out_dir.rglob('*') if f.is_file()) / (1024 * 1024)
    print(f'LZ4 texture pack built & verified in {time.time()-t0:.1f}s ({pack_mb:.2f} MiB on disk, sha256={manifest_sha[:12]}...): '
          f'P8={stats["P8"][0]}, P8q={stats["P8q"][0]}, A8={stats["A8"][0]}, RGBA8={stats["RGBA8"][0]}, '
          f'DXT={stats["DXT"][0]}, skipped={stats["skipped"]}; '
          f'omitting {len(skip_streams)} .resS files ({saved_mb:.1f} MiB saved)')
    return skip_streams


def main():
    if len(sys.argv) < 4:
        sys.exit("Usage: stage_vita_data.py <Unpacking_Data> <radical_dir> <ux0_dir> [--skip-audio] [--ww2ogg PATH]")
    src_data = Path(sys.argv[1])
    radical_dir = Path(sys.argv[2])
    ux0 = Path(sys.argv[3])
    skip_audio = "--skip-audio" in sys.argv
    ww2ogg = None
    for i, a in enumerate(sys.argv):
        if a == "--ww2ogg" and i + 1 < len(sys.argv):
            ww2ogg = sys.argv[i + 1]

    base = ux0 / 'data' / 'unpacking'
    dst_data = base / 'Data'
    dst_tt = base / 'typetrees'

    skip_streams = build_texpack(src_data, radical_dir, dst_data / 'radical-textures')
    stage_files(src_data, dst_data, skip_streams)

    dst_tt.mkdir(parents=True, exist_ok=True)
    cached_schema = radical_dir / 'work' / 'typetrees' / '2019.4.41f1.bin'
    if cached_schema.is_file():
        shutil.copy2(cached_schema, dst_tt / '2019.4.41f1.bin')
        print(f'Copied schema 2019.4.41f1.bin to {dst_tt}')
    else:
        gen_schema = radical_dir / 'tools' / 'typetrees' / 'gen_schema.py'
        print('Generating Unity 2019.4.41f1 type-tree schema...')
        subprocess.run([sys.executable, str(gen_schema), '2019.4.41f1', '--out', str(dst_tt)], check=True)

    if not skip_audio:
        export_script = Path(__file__).resolve().parent / 'export_wwise.py'
        cmd = [sys.executable, str(export_script), str(src_data.parent), str(dst_data / 'wwise')]
        if ww2ogg:
            cmd += ['--ww2ogg', ww2ogg]
        print('Exporting Wwise audio banks...')
        subprocess.run(cmd, check=True)


if __name__ == '__main__':
    main()
