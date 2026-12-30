# Unpacking (PS Vita)

Unofficial PlayStation Vita port of **Unpacking** (`UNPK00001`), built on the open-source Unity-compatible runtime [xob0t/radical](https://github.com/xob0t/radical) ([vitarender fork](https://github.com/vitarender/radical/tree/vitarender)), [dn2cpp](https://github.com/takuma-komatsu/dn2cpp), and **[VitaRender](https://github.com/vitarender/Vitarender-public)** (an independent PlayStation Vita `SceGxm` graphics runtime & OpenGL ES 2.0 layer, using the `VitaRenderGxmOverlay` addon).

> **Testing status:** **Hardware-tested** on physical PS Vita (FW 3.65) at 60 FPS with audio, local saves, custom LiveArea, LZ4-compressed data, and the `L + R + SELECT` VitaRender overlay menu.

## Requirements

- **Legally owned PC copy of Unpacking** (Steam Build `20252641`, Unity `2019.4.41f1` Mono build). No commercial game files are included.
- **PS Vita / PS TV** running HENkaku / Ensō (3.60–3.65) or **Vita3K**.
- **`libshacccg.suprx`** installed in `ur0:data/libshacccg.suprx`.
- ~420 MiB free on `ux0:` for LZ4-compressed game data and converted Wwise Ogg audio.

## Install & Data Layout

1. Install `Unpacking-UNPK00001.vpk` via VitaShell or Vita3K.
2. Stage your PC game files, Unity `2019.4.41f1` type-tree schema, LZ4 texture pack (omitting raw `.resS` files), and Wwise Ogg audio pack:
   ```powershell
   python tools/stage_vita_data.py "<Unpacking>\Unpacking_Data" "<radical>" "<output_ux0>"
   ```
3. Copy `data/unpacking/` to `ux0:data/unpacking/` on your PS Vita (saves, logs, shader cache, and overlay config live in the same folder):
   ```text
   ux0:data/unpacking/
   ├── Data/
   │   ├── globalgamemanagers, level0..level12, sharedassets*.assets
   │   ├── radical-textures/{manifest.bin, textures.bin}
   │   ├── radical-textures.required
   │   └── wwise/{wwise_graph.bin, audio.oggpack}
   ├── typetrees/2019.4.41f1.bin
   └── saves/ (created at run time: main.sav, save0.sav, PlayerPrefs.txt)
   ```

## Controls

- **Front touchscreen:** Tap / drag directly to open boxes, pick up, move, and place items.
- **Left stick:** Move cursor / navigate menus.
- **D-Pad:** Navigate menus; Up / Down zooms in / out during gameplay.
- **Right stick:** Pan room camera.
- **Cross (`×`) / Circle (`○`):** Pick up, place, confirm / cancel, rotate item.
- **Square (`□`) / Triangle (`△`):** Rotate / secondary interaction.
- **L / R:** Switch rooms / album pages.
- **Start / Select:** Pause menu / Photo Mode.
- **Diary name:** Opens the native PS Vita system keyboard (`SceImeDialog`).
- **`L + R + SELECT`:** Open the **VitaRender** overlay menu.

## In-Game Menu (`L + R + SELECT`)

- **Cheats:** Complete Level (Normal / Dark Star), Unlock All Stickers, Place Items Anywhere.
- **Performance:** Live FPS/frametime HUD, CPU/GPU/VRAM telemetry, tap-HUD async JPG screenshots.
- **Game Options:** V-Sync, CPU/GPU clocks, boot splash, Rear Touch L2/R2 toggle (off by default).
- **Tools:** Export diagnostic logs (`ux0:data/vitarender/logs/UNPK00001_logs.txt`) and capture screenshots.

## Build from Source

Requires sibling checkouts of [vitarender/radical](https://github.com/vitarender/radical/tree/vitarender) (`vitarender` branch, with `dn2cpp` + hard-float VitaSDK + .NET SDK + Python 3 with `UnityPy`, `numpy`, `lz4`) and [Vitarender-public](https://github.com/vitarender/Vitarender-public), plus CMake ≥ 3.16, Ninja, `ww2ogg` (`packed_codebooks_aoTuV_603.bin`), and a DXBC → Cg shader translator (`RADICAL_SHADER_TRANSLATOR`).

```powershell
# 1. Extract and translate Unpacking DXBC shaders to Vita Cg
python tools/extract_shaders.py "<Unpacking>\Unpacking_Data" work/shaders
python tools/translate_shaders.py work/shaders work/cg --translator-dir "<dxbc-to-cg-dir>"

# 2. Build Unpacking-UNPK00001.vpk
$env:UNPACKING_DIR = "<path-to-Unpacking>"
$env:RADICAL_ROOT = "<path-to-radical>"
powershell -ExecutionPolicy Bypass -File tools/build_vita.ps1
```

## Credits & Licences

- **Port by Papileno**
- **Unpacking** © Witch Beam / Humble Games. Supply your own legally owned copy of the game.
- **[VitaRender](https://github.com/vitarender/Vitarender-public)** (The Unlicense) — independent PlayStation Vita (`SceGxm`) graphics runtime & OpenGL ES 2.0 layer (`VitaRenderGxmOverlay`).
- **[xob0t/radical](https://github.com/xob0t/radical)** — open-source Unity-compatible runtime & PS Vita host.
- **[takuma-komatsu/dn2cpp](https://github.com/takuma-komatsu/dn2cpp)** — .NET IL to C++ AOT transpiler.
- **[ww2ogg](https://github.com/hcs64/ww2ogg)** (hcs64, BSD) and **Xiph.Org libogg / libvorbis** (BSD-3-Clause) — Wwise Vorbis conversion and decoding.
