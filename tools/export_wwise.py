"""Convert Unpacking Wwise soundbanks (.bnk + .wem) into wwise_graph.bin and audio.oggpack for PS Vita."""
import argparse
import concurrent.futures
import glob
import os
import shutil
import struct
import subprocess
import sys
import tempfile
from pathlib import Path


class Reader:
    def __init__(self, b: bytes):
        self.b = b
        self.p = 0

    def u8(self) -> int:
        v = self.b[self.p]
        self.p += 1
        return v

    def u16(self) -> int:
        v = struct.unpack_from("<H", self.b, self.p)[0]
        self.p += 2
        return v

    def i16(self) -> int:
        v = struct.unpack_from("<h", self.b, self.p)[0]
        self.p += 2
        return v

    def u32(self) -> int:
        v = struct.unpack_from("<I", self.b, self.p)[0]
        self.p += 4
        return v

    def i32(self) -> int:
        v = struct.unpack_from("<i", self.b, self.p)[0]
        self.p += 4
        return v

    def f32(self) -> float:
        v = struct.unpack_from("<f", self.b, self.p)[0]
        self.p += 4
        return v

    def f64(self) -> float:
        v = struct.unpack_from("<d", self.b, self.p)[0]
        self.p += 8
        return v

    def skip(self, n: int) -> None:
        self.p += n

    def varint(self) -> int:
        v = 0
        for _ in range(5):
            b = self.u8()
            v = (v << 7) | (b & 0x7F)
            if not (b & 0x80):
                break
        return v


def parse_node_base_params(r: Reader):
    r.u8()
    nfx = r.u8()
    if nfx > 0:
        r.u8()
        r.skip(nfx * 7)
    r.u8()
    nmeta = r.u8()
    if nmeta > 0:
        r.skip(nmeta * 6)
    r.u8()
    bus_id = r.u32()
    parent_id = r.u32()
    r.u8()
    props_f = {}
    props_i = {}
    nprop = r.u8()
    pids = [r.u8() for _ in range(nprop)]
    for pid in pids:
        props_f[pid] = struct.unpack_from("<f", r.b, r.p)[0]
        props_i[pid] = struct.unpack_from("<i", r.b, r.p)[0]
        r.p += 4
    nrprop = r.u8()
    rpids = [r.u8() for _ in range(nrprop)]
    for _ in rpids:
        r.f32()
        r.f32()
    pos_bits = r.u8()
    if (pos_bits & 0x01) and (pos_bits & 0x02):
        bits3d = r.u8()
        if ((bits3d >> 5) & 0x03) in (2, 3):
            r.u8()
            r.f32()
            r.skip(r.u32() * 16)
            r.skip(r.u32() * 20)
    aux_bits = r.u8()
    if aux_bits & 0x08:
        r.skip(16)
    r.u32()
    r.u8()
    r.u8()
    r.u16()
    r.u8()
    r.u8()
    for _ in range(r.varint()):
        r.varint()
        r.u8()
        r.u8()
    for _ in range(r.varint()):
        r.u32()
        r.u8()
        for _ in range(r.varint()):
            r.u32()
            r.u32()
    for _ in range(r.u16()):
        r.u32()
        r.u8()
        r.u8()
        r.varint()
        r.u32()
        r.u8()
        r.skip(r.u16() * 12)
    vol_db = props_f.get(0, 0.0)
    pitch_cents = props_f.get(2, 0.0)
    loop_flag = 1 if (58 in props_i and props_i[58] == 0) else 0
    return parent_id, bus_id, vol_db, pitch_cents, loop_flag


def parse_music_node_params(r: Reader):
    r.u8()
    nbp = parse_node_base_params(r)
    children = [r.u32() for _ in range(r.u32())]
    r.skip(23)
    r.skip(r.u32() * 24)
    return nbp, children


def parse_music_trans_rules(r: Reader):
    for _ in range(r.u32()):
        r.skip(r.u32() * 4)
        r.skip(r.u32() * 4)
        r.skip(47)
        if r.u8():
            r.skip(30)


def parse_wem_header(wem_bytes: bytes):
    """Return (channels, sample_rate, total_samples) from a Wwise RIFF/WAVE Vorbis WEM."""
    if len(wem_bytes) < 48 or wem_bytes[:4] != b"RIFF":
        return 1, 48000, 48000
    pos = 12
    ch, rate, samples = 1, 48000, 48000
    while pos + 8 <= len(wem_bytes):
        tag, sz = struct.unpack_from("<4sI", wem_bytes, pos)
        if tag == b"fmt " and pos + 8 + 16 <= len(wem_bytes):
            codec, ch, rate = struct.unpack_from("<HHI", wem_bytes, pos + 8)
            if codec == 0xFFFF and sz >= 24 and pos + 8 + 24 <= len(wem_bytes):
                samples = struct.unpack_from("<I", wem_bytes, pos + 8 + 24)[0]
            break
        pos += 8 + sz + (sz & 1)
    return ch, rate, samples


def parse_bnk(bnk_path: Path, embedded_wems: dict, events: dict, actions: dict, nodes: dict):
    data = bnk_path.read_bytes()
    pos = 0
    didx = {}
    data_chunk = b""
    hirc = None
    while pos + 8 <= len(data):
        tag, sz = struct.unpack_from("<4sI", data, pos)
        body = data[pos + 8 : pos + 8 + sz]
        if tag == b"DIDX":
            for i in range(0, sz, 12):
                sid, off, length = struct.unpack_from("<III", body, i)
                didx[sid] = (off, length)
        elif tag == b"DATA":
            data_chunk = body
        elif tag == b"HIRC":
            hirc = body
        pos += 8 + sz

    for sid, (off, length) in didx.items():
        if sid not in embedded_wems:
            embedded_wems[sid] = data_chunk[off : off + length]

    if not hirc:
        return
    cnt = struct.unpack_from("<I", hirc, 0)[0]
    p = 4
    for _ in range(cnt):
        t = hirc[p]
        sz = struct.unpack_from("<I", hirc, p + 1)[0]
        oid = struct.unpack_from("<I", hirc, p + 5)[0]
        pay = hirc[p + 9 : p + 5 + sz]
        p += 5 + sz

        r = Reader(pay)
        if t == 4:  # Event
            n = r.varint()
            events[oid] = [r.u32() for _ in range(n)]
        elif t == 3:  # Action
            scope = r.u8()
            atype = r.u8()
            target = r.u32()
            actions[oid] = (scope, atype, target)
        elif t == 2:  # Sound
            pl = r.u32()
            stype = r.u8()
            src_id = r.u32()
            _msz = r.u32()
            _flags = r.u8()
            if (pl & 0x0F) == 2:
                r.skip(r.u32())
                src_id = 0  # silence plugin
            _pid, _bid, vol_db, pitch_cents, loop = parse_node_base_params(r)
            nodes[oid] = ("sound", src_id, vol_db, pitch_cents, loop, 1 if stype != 0 else 0)
        elif t == 5:  # RanSeq
            _pid, _bid, vol_db, pitch_cents, loop = parse_node_base_params(r)
            ulc = r.u16()
            r.skip(20)
            mode = r.u8()  # 0=random, 1=sequence
            _bv = r.u8()
            ch = [r.u32() for _ in range(r.u32())]
            is_loop = 1 if (loop or ulc == 0) else 0
            nodes[oid] = ("ranseq", vol_db, pitch_cents, is_loop, mode, ch)
        elif t == 6:  # Switch
            _pid, _bid, vol_db, pitch_cents, loop = parse_node_base_params(r)
            gtype = r.u8()
            gid = r.u32()
            defsw = r.u32()
            _cont = r.u8()
            _ch = [r.u32() for _ in range(r.u32())]
            cases = []
            for _ in range(r.u32()):
                swid = r.u32()
                cids = [r.u32() for _ in range(r.u32())]
                cases.append((swid, cids))
            nodes[oid] = ("switch", vol_db, gtype, gid, defsw, cases)
        elif t == 7:  # ActorMixer
            _pid, _bid, vol_db, _pc, _lp = parse_node_base_params(r)
            ch = [r.u32() for _ in range(r.u32())]
            nodes[oid] = ("mixer", vol_db, ch)
        elif t == 10:  # MusicSegment
            (_pid, _bid, vol_db, _pc, _lp), ch = parse_music_node_params(r)
            dur = r.f64()
            nodes[oid] = ("mseg", vol_db, float(dur), ch)
        elif t == 11:  # MusicTrack
            r.u8()
            srcs = []
            for _ in range(r.u32()):
                pl = r.u32()
                _st = r.u8()
                sid = r.u32()
                _msz = r.u32()
                _fl = r.u8()
                if (pl & 0x0F) == 2:
                    r.skip(r.u32())
                    sid = 0
                srcs.append(sid)
            pl_items = []
            npl = r.u32()
            for _ in range(npl):
                sub_idx = r.u32()
                src_id = r.u32()
                _ev = r.u32()
                r.skip(32)
                pl_items.append((sub_idx, src_id))
            if npl > 0:
                r.u32()
            for _ in range(r.u32()):
                r.u32()
                r.u32()
                r.skip(r.u32() * 12)
            _pid, _bid, vol_db, _pc, _lp = parse_node_base_params(r)
            ttype = r.u8()
            sw_gtype, sw_gid, sw_def, sw_assoc = 0, 0, 0, []
            if ttype == 3:
                sw_gtype = r.u8()
                sw_gid = r.u32()
                sw_def = r.u32()
                sw_assoc = [r.u32() for _ in range(r.u32())]
                r.skip(29)
            r.u32()
            # Map subtrack index -> first valid source_id
            sub_map = {}
            for sub_idx, src_id in pl_items:
                if src_id != 0 and sub_idx not in sub_map:
                    sub_map[sub_idx] = src_id
            ordered_srcs = [sub_map[k] for k in sorted(sub_map)] if sub_map else [s for s in srcs if s != 0]
            nodes[oid] = ("mtrack", vol_db, ttype, ordered_srcs, sw_gtype, sw_gid, sw_def, sw_assoc)
        elif t == 12:  # MusicSwitch
            (_pid, _bid, vol_db, _pc, _lp), _ch = parse_music_node_params(r)
            parse_music_trans_rules(r)
            r.u8()
            depth = r.u32()
            args = [r.u32() for _ in range(depth)]
            arg_types = [r.u8() for _ in range(depth)]
            tsz = r.u32()
            _mode = r.u8()
            tree = []
            for i in range(tsz // 12):
                key, val, _w, _pr = struct.unpack_from("<IIHH", pay, r.p + i * 12)
                tree.append((key, val))
            nodes[oid] = ("mswitch", vol_db, list(zip(args, arg_types)), tree)
        elif t == 13:  # MusicPlaylist
            (_pid, _bid, vol_db, _pc, _lp), ch = parse_music_node_params(r)
            # Use the child MusicSegment IDs from MusicNodeParams directly.
            nodes[oid] = ("mplaylist", vol_db, 1, ch)


def find_ww2ogg(explicit: str | None) -> tuple[Path, Path]:
    cands = []
    if explicit:
        cands.append(Path(explicit))
    if os.environ.get("WW2OGG"):
        cands.append(Path(os.environ["WW2OGG"]))
    found = shutil.which("ww2ogg")
    if found:
        cands.append(Path(found))
    # Common local tooling path beside sibling radical checkout
    here = Path(__file__).resolve()
    for depth in (2, 3):
        if len(here.parents) > depth:
            cands.append(here.parents[depth] / "radical" / "work" / ".tooling" / "ww2ogg" / "ww2ogg.exe")
    for c in cands:
        exe = c / "ww2ogg.exe" if c.is_dir() else c
        if exe.is_file():
            pcb = exe.parent / "packed_codebooks_aoTuV_603.bin"
            if pcb.is_file():
                return exe, pcb
    raise FileNotFoundError("ww2ogg.exe + packed_codebooks_aoTuV_603.bin not found; pass --ww2ogg")


def convert_batch(ww2ogg_exe: Path, pcb_path: Path, items: list[tuple[int, bytes | Path, bool]], tmp_root: Path):
    """Convert a batch of WEMs to Ogg Vorbis bytes using ww2ogg."""
    out = {}
    failed = 0
    for wid, src, is_stream in items:
        if isinstance(src, Path):
            in_path = src
            wem_hdr = src.read_bytes()[:128]
        else:
            in_path = tmp_root / f"{wid}.wem"
            in_path.write_bytes(src)
            wem_hdr = src[:128]
        out_path = tmp_root / f"{wid}.ogg"
        res = subprocess.run(
            [str(ww2ogg_exe), str(in_path), "-o", str(out_path), "--pcb", str(pcb_path)],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        if res.returncode == 0 and out_path.is_file():
            ch, rate, samples = parse_wem_header(wem_hdr)
            out[wid] = (out_path.read_bytes(), ch, rate, samples, is_stream)
            out_path.unlink(missing_ok=True)
        else:
            failed += 1
        if not isinstance(src, Path):
            in_path.unlink(missing_ok=True)
    return out, failed


def main():
    ap = argparse.ArgumentParser(description="Export Unpacking Wwise soundbanks to Ogg pack + graph")
    ap.add_argument("game_dir", help="Path to Unpacking install directory (containing Unpacking_Data)")
    ap.add_argument("out_dir", help="Output wwise directory (e.g. <staged>/Data/wwise)")
    ap.add_argument("--ww2ogg", help="Path to ww2ogg.exe or folder containing it")
    ap.add_argument("--jobs", type=int, default=min(16, os.cpu_count() or 8))
    args = ap.parse_args()

    ww2ogg_exe, pcb_path = find_ww2ogg(args.ww2ogg)
    bank_dir = Path(args.game_dir) / "Unpacking_Data" / "StreamingAssets" / "Audio" / "GeneratedSoundBanks" / "Windows"
    if not bank_dir.is_dir():
        sys.exit(f"SoundBank directory not found: {bank_dir}")

    embedded_wems: dict[int, bytes] = {}
    events: dict[int, list[int]] = {}
    actions: dict[int, tuple[int, int, int]] = {}
    nodes: dict[int, tuple] = {}

    for bnk in ("Logo_SoundBank.bnk", "Main_SoundBank.bnk"):
        p = bank_dir / bnk
        if p.is_file():
            parse_bnk(p, embedded_wems, events, actions, nodes)

    external_wems: dict[int, Path] = {}
    for wp in glob.glob(str(bank_dir / "*.wem")):
        p = Path(wp)
        try:
            external_wems[int(p.stem)] = p
        except ValueError:
            pass

    # Collect every WEM ID referenced by any Sound or MusicTrack node
    needed_wems: dict[int, tuple[bytes | Path, bool]] = {}
    for nd in nodes.values():
        if nd[0] == "sound" and nd[1] != 0:
            wid = nd[1]
            if wid in external_wems:
                needed_wems[wid] = (external_wems[wid], True)
            elif wid in embedded_wems:
                needed_wems[wid] = (embedded_wems[wid], bool(nd[5]))
        elif nd[0] == "mtrack":
            for wid in nd[3]:
                if wid in external_wems:
                    needed_wems[wid] = (external_wems[wid], True)
                elif wid in embedded_wems:
                    needed_wems[wid] = (embedded_wems[wid], True)

    print(
        f"Parsed {len(events)} events, {len(actions)} actions, {len(nodes)} nodes; "
        f"converting {len(needed_wems)} WEMs ({sum(1 for _, st in needed_wems.values() if st)} streaming)..."
    )

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    pack_path = out_dir / "audio.oggpack"
    graph_path = out_dir / "wwise_graph.bin"

    # Parallel conversion via ww2ogg
    all_items = [(wid, src, st) for wid, (src, st) in sorted(needed_wems.items())]
    chunks = [all_items[i :: args.jobs] for i in range(args.jobs) if all_items[i :: args.jobs]]
    converted = {}
    total_failed = 0
    with tempfile.TemporaryDirectory(prefix="unpacking_wwise_") as tmp:
        tmp_path = Path(tmp)
        with concurrent.futures.ThreadPoolExecutor(max_workers=len(chunks)) as ex:
            futs = []
            for idx, ch in enumerate(chunks):
                sub = tmp_path / f"w{idx}"
                sub.mkdir()
                futs.append(ex.submit(convert_batch, ww2ogg_exe, pcb_path, ch, sub))
            for fut in concurrent.futures.as_completed(futs):
                res_map, fail_cnt = fut.result()
                converted.update(res_map)
                total_failed += fail_cnt

    # Write audio.oggpack sequentially
    wem_table = []
    with open(pack_path, "wb") as pf:
        for wid in sorted(converted):
            ogg_bytes, ch, rate, samples, is_stream = converted[wid]
            off = pf.tell()
            pf.write(ogg_bytes)
            wem_table.append((wid, off, len(ogg_bytes), ch, rate, samples, 1 if is_stream else 0))

    # Write wwise_graph.bin (version 1)
    # Header: magic "UWWS", version u32=1, wem_count, event_count, node_count
    buf = bytearray()
    buf += struct.pack("<4sIIII", b"UWWS", 1, len(wem_table), len(events), len(nodes))
    for wid, off, sz, ch, rate, samples, is_stream in wem_table:
        buf += struct.pack("<IqIBBII", wid, off, sz, ch, is_stream, rate, samples)

    for eid, aids in sorted(events.items()):
        acts = [actions[a] for a in aids if a in actions]
        buf += struct.pack("<IH", eid, len(acts))
        for scope, atype, target in acts:
            buf += struct.pack("<BBI", scope, atype, target)

    # Node type codes: 2=sound, 5=ranseq, 6=switch, 7=mixer, 10=mseg, 11=mtrack, 12=mswitch, 13=mplaylist
    for nid, nd in sorted(nodes.items()):
        kind = nd[0]
        if kind == "sound":
            _, src_id, vol_db, pitch_cents, loop, is_stream = nd
            buf += struct.pack("<IBIffBB", nid, 2, src_id, vol_db, pitch_cents, loop, is_stream)
        elif kind == "ranseq":
            _, vol_db, pitch_cents, loop, mode, ch = nd
            buf += struct.pack("<IBffBBH", nid, 5, vol_db, pitch_cents, loop, mode, len(ch))
            for c in ch:
                buf += struct.pack("<I", c)
        elif kind == "switch":
            _, vol_db, gtype, gid, defsw, cases = nd
            buf += struct.pack("<IBfBIIH", nid, 6, vol_db, gtype, gid, defsw, len(cases))
            for swid, cids in cases:
                buf += struct.pack("<IH", swid, len(cids))
                for c in cids:
                    buf += struct.pack("<I", c)
        elif kind == "mixer":
            _, vol_db, ch = nd
            buf += struct.pack("<IBfH", nid, 7, vol_db, len(ch))
            for c in ch:
                buf += struct.pack("<I", c)
        elif kind == "mseg":
            _, vol_db, dur, ch = nd
            buf += struct.pack("<IBffH", nid, 10, vol_db, dur, len(ch))
            for c in ch:
                buf += struct.pack("<I", c)
        elif kind == "mtrack":
            _, vol_db, ttype, srcs, sw_gtype, sw_gid, sw_def, sw_assoc = nd
            buf += struct.pack("<IBfBH", nid, 11, vol_db, ttype, len(srcs))
            for s in srcs:
                buf += struct.pack("<I", s)
            buf += struct.pack("<BIIH", sw_gtype, sw_gid, sw_def, len(sw_assoc))
            for a in sw_assoc:
                buf += struct.pack("<I", a)
        elif kind == "mswitch":
            _, vol_db, margs, tree = nd
            buf += struct.pack("<IBfBH", nid, 12, vol_db, len(margs), len(tree))
            for gid, gtype in margs:
                buf += struct.pack("<IB", gid, gtype)
            for key, val in tree:
                buf += struct.pack("<II", key, val)
        elif kind == "mplaylist":
            _, vol_db, loop, segs = nd
            buf += struct.pack("<IBfBH", nid, 13, vol_db, loop, len(segs))
            for s in segs:
                buf += struct.pack("<I", s)

    graph_path.write_bytes(buf)
    print(
        f"Done! {len(wem_table)} Ogg streams ({total_failed} failed) -> "
        f"{pack_path.name} ({pack_path.stat().st_size / 1048576:.1f} MiB), "
        f"{graph_path.name} ({len(buf) / 1024:.1f} KiB)"
    )


if __name__ == "__main__":
    main()
