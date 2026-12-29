"""Translate Unpacking's extracted DXBC shaders into Cg for PS Vita (including Hidden/CC_* and Hidden/Custom/*)."""
import hashlib
import json
import os
import shutil
import sys
from pathlib import Path


def should_include(name: str) -> bool:
    if name.startswith("Hidden/"):
        return (
            name.startswith("Hidden/CC_")
            or name.startswith("Hidden/Custom/")
            or name == "Hidden/OverlayComposite"
        )
    if name.startswith("Legacy ") or name.endswith("(Surface)"):
        return False
    return True


def main() -> None:
    if len(sys.argv) < 3:
        sys.exit("Usage: translate_shaders.py <work/shaders> <out-cg-dir> [--translator-dir DIR] [--no-check]")

    src = Path(sys.argv[1])
    out = Path(sys.argv[2])
    no_check = "--no-check" in sys.argv
    tr_dir = None
    for i, a in enumerate(sys.argv):
        if a == "--translator-dir" and i + 1 < len(sys.argv):
            tr_dir = Path(sys.argv[i + 1])
    if tr_dir is None:
        env_dir = os.environ.get("RADICAL_SHADER_TRANSLATOR")
        if env_dir:
            tr_dir = Path(env_dir)
    if tr_dir is None or not tr_dir.is_dir():
        sys.exit("DXBC->Cg translator directory not found; pass --translator-dir DIR or set RADICAL_SHADER_TRANSLATOR.")

    sys.path.insert(0, str(tr_dir))
    import disasm
    from dxbc import Program
    import translate

    shaders = json.loads((src / "shaders.json").read_text(encoding="utf-8"))
    if out.exists():
        shutil.rmtree(out)
    out.mkdir(parents=True)

    rows, done, bad = [], {}, []

    def stage(v):
        key = v["dxbc"], json.dumps([v["buffers"], v["textures"]])
        if key not in done:
            prog = Program(disasm.disassemble((src / "dxbc" / f"{v['dxbc']}.dxbc").read_bytes()))
            cg = translate.Translator(prog, v).cg()
            why = None if no_check else translate.check(prog, v, cg)
            if why:
                raise translate.Unsupported(why)
            ext = ".frag.cg" if prog.stage == "p" else ".vert.cg"
            fname = hashlib.sha256(cg.encode()).hexdigest()[:12] + ext
            (out / fname).write_text(cg, newline="\n", encoding="utf-8")
            done[key] = fname
        return done[key]

    for name, data in sorted(shaders.items()):
        if not should_include(name):
            continue
        for pi, ps in enumerate(data["passes"]):
            if not ps["vertex"]:
                continue
            kw_sets = {tuple(v["keywords"]) for k in ("vertex", "fragment") for v in ps[k]}
            for kw in sorted(kw_sets):
                if any("STEREO" in k or "INSTANCING" in k or "SOFTPARTICLES" in k for k in kw):
                    continue
                best = lambda vs: max((v for v in vs if set(v["keywords"]) <= set(kw)), key=lambda v: len(v["keywords"]), default=None)
                va, vb = best(ps["vertex"]), best(ps["fragment"])
                if not va or not vb:
                    continue
                try:
                    rows.append((name, pi, " ".join(kw) or "-", stage(va), stage(vb)))
                except (translate.Unsupported, ValueError, KeyError) as exc:
                    bad.append((name, pi, " ".join(kw), f"{type(exc).__name__}: {exc}"))

    manifest = "radical-cg-programs 1\n" + "".join("program\t" + "\t".join(map(str, r)) + "\n" for r in rows)
    (out / "cg-programs.txt").write_text(manifest, newline="\n", encoding="utf-8")
    print(f"{len(rows)} programs from {len({r[0] for r in rows})} shaders; {len(list(out.glob('*.cg')))} files")
    for b in bad:
        print("NOT TRANSLATED", *b)


if __name__ == "__main__":
    main()
