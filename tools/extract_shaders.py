"""Extract Unity 2019.4 D3D11 DXBC shaders from Unpacking_Data for Cg translation."""
import hashlib, json, os, struct, sys
from pathlib import Path
import lz4.block
import UnityPy


def extract_subprogram(blob_bytes, sp, name_by_idx, out_dxbc):
    b = blob_bytes[sp['m_BlobIndex']]
    pos = 0
    # Unity 2019.4 subprogram blob: skip header (24 bytes) then keyword count + strings + code length + DXBC
    idx = b.find(b'DXBC')
    if idx < 0:
        return None
    dx = b[idx:]
    h = hashlib.sha256(dx).hexdigest()[:16]
    p = out_dxbc / f'{h}.dxbc'
    if not p.exists():
        p.write_bytes(dx)

    kws = []
    for ki in sp.get('m_GlobalKeywordIndices', []) + sp.get('m_LocalKeywordIndices', []):
        nm = name_by_idx.get(ki)
        if nm:
            kws.append(nm)

    slot_by_name = {b['m_NameIndex']: b['m_Index'] for b in sp.get('m_ConstantBufferBindings', [])}
    buffers = []
    for cb in sp.get('m_ConstantBuffers', []):
        slot = slot_by_name.get(cb['m_NameIndex'])
        if slot is None:
            continue
        members = []
        for mp in cb.get('m_MatrixParams', []):
            members.append({
                'name': name_by_idx.get(mp['m_NameIndex'], f'm_{mp["m_NameIndex"]}'),
                'type': mp.get('m_Type', 0),
                'rows': mp.get('m_RowCount', 4),
                'cols': 4,
                'matrix': 1,
                'array': mp.get('m_ArraySize', 0),
                'offset': mp.get('m_Index', 0),
            })
        for vp in cb.get('m_VectorParams', []):
            members.append({
                'name': name_by_idx.get(vp['m_NameIndex'], f'v_{vp["m_NameIndex"]}'),
                'type': vp.get('m_Type', 0),
                'rows': vp.get('m_Dim', 4),
                'cols': 1,
                'matrix': 0,
                'array': vp.get('m_ArraySize', 0),
                'offset': vp.get('m_Index', 0),
            })
        buffers.append({
            'name': name_by_idx.get(cb['m_NameIndex'], f'cb_{slot}'),
            'size': cb.get('m_Size', 0),
            'slot': slot,
            'members': members,
        })

    textures = []
    for tp in sp.get('m_TextureParams', []):
        textures.append({
            'name': name_by_idx.get(tp['m_NameIndex'], f't_{tp["m_Index"]}'),
            'index': tp.get('m_Index', 0),
            'sampler': tp.get('m_SamplerIndex', -1),
            'dim': tp.get('m_Dim', 2),
        })

    return {'keywords': sorted(set(kws)), 'dxbc': h, 'buffers': buffers, 'textures': textures}


def main():
    if len(sys.argv) < 3:
        sys.exit("Usage: extract_shaders.py <Unpacking_Data> <out_dir>")
    data_dir = Path(sys.argv[1])
    out_dir = Path(sys.argv[2])
    out_dxbc = out_dir / 'dxbc'
    out_dxbc.mkdir(parents=True, exist_ok=True)

    found = {}
    files = sorted([p for p in data_dir.iterdir() if p.is_file() and (p.suffix == '.assets' or p.name.startswith('level'))])
    for extra in ('Resources/unity default resources', 'Resources/unity_builtin_extra'):
        ep = data_dir / extra
        if ep.is_file():
            files.append(ep)

    for path in files:
        env = UnityPy.load(str(path))
        for obj in env.objects:
            if obj.type.name != 'Shader':
                continue
            t = obj.read_typetree()
            pf = t.get('m_ParsedForm')
            if not pf:
                continue
            name = pf.get('m_Name', '')
            if not name or name in found:
                continue
            platforms = t.get('platforms', [])
            if 4 not in platforms:
                continue
            pi = platforms.index(4)
            offsets = t['offsets'][pi]
            clens = t['compressedLengths'][pi]
            dlens = t['decompressedLengths'][pi]
            raw_blob = bytes(t['compressedBlob'])
            # Decompress all segments for platform 4 (D3D11)
            segs = [lz4.block.decompress(raw_blob[off:off + clen], uncompressed_size=dlen)
                    for off, clen, dlen in zip(offsets, clens, dlens)]
            entries = []
            for seg in segs:
                cnt = struct.unpack_from('<i', seg, 0)[0]
                if cnt <= 0:
                    continue
                # Unity 2019.3+ uses 12-byte table entries (offset, length, segment) or 8-byte (offset, length).
                first_off = struct.unpack_from('<i', seg, 4)[0]
                stride = 12 if first_off == 4 + 12 * cnt else 8
                for k in range(cnt):
                    boff, blen = struct.unpack_from('<ii', seg, 4 + stride * k)
                    entries.append(seg[boff:boff + blen])

            passes = []
            for ss in pf.get('m_SubShaders', [])[:1]:
                for ps in ss.get('m_Passes', []):
                    name_by_idx = {v: k for k, v in ps.get('m_NameIndices', [])}
                    P = {'state': ps.get('m_State', {}), 'vertex': [], 'fragment': [], 'type': ps.get('m_Type', 0)}
                    for st, key in (('progVertex', 'vertex'), ('progFragment', 'fragment')):
                        seen_kw = set()
                        for sp in ps.get(st, {}).get('m_SubPrograms', []):
                            # Unity 2019.4 GpuProgramType: 15/16 = DX11 Vertex SM40/SM50, 17/18 = DX11 Pixel SM40/SM50.
                            gpt = sp.get('m_GpuProgramType', -1)
                            if key == 'vertex' and gpt not in (15, 16):
                                continue
                            if key == 'fragment' and gpt not in (17, 18):
                                continue
                            bi = sp.get('m_BlobIndex', -1)
                            if bi < 0 or bi >= len(entries):
                                continue
                            item = extract_subprogram(entries, sp, name_by_idx, out_dxbc)
                            if item:
                                kw_key = tuple(item['keywords'])
                                if kw_key not in seen_kw:
                                    seen_kw.add(kw_key)
                                    P[key].append(item)
                    passes.append(P)
            found[name] = {'file': path.name, 'id': obj.path_id, 'passes': passes}

    (out_dir / 'shaders.json').write_text(json.dumps(found, indent=1), encoding='utf-8')
    print(f'Extracted {len(found)} shaders to {out_dir} ({len(list(out_dxbc.glob("*.dxbc")))} unique DXBC blobs)')


if __name__ == '__main__':
    main()
