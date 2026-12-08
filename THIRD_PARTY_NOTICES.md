# Third-party notices

TerraVista's original code and documentation are copyright © 2026 HansJack and distributed under the MIT License. The mod ZIP contains the TerraVista assembly, mod metadata, shader source, translations and license notices. Vintage Story supplies the runtime libraries and game assets. [TerraVista license](LICENSE)

## Vintage Story and shader resources

Vintage Story, its engine, block models, texture atlases, UI and game shaders are the work of Anego Studios and their respective contributors. The 1.23.0-pre.3 assemblies credit **Copyright © 2016–2026 Anego Studios**. TerraVista references `VintagestoryAPI`, `VintagestoryLib` and `VSEssentials` from the installed game. The developer publishes separate terms for the API and Essentials source. The game's `credits.txt` lists contributors to the artwork and other assets. [Vintage Story](https://www.vintagestory.at/) · [API terms](https://github.com/anegostudios/vsapi/blob/master/license.txt) · [Essentials terms](https://github.com/anegostudios/vsessentialsmod/blob/master/license.txt)

The TerraVista shaders resolve `vertexflagbits.ash`, `vertexwarp.vsh`, `shadowcoords.vsh`, `fogandlight.fsh` and `colormap.vsh` from the game at runtime. The distant water and rain shading in `assets/terravista/shaders/terravistahorizon.fsh` follows the behavior and equations of the game's `chunkliquid.fsh`. Anego Studios and the relevant contributors retain their rights in the upstream shader material. The screen-space dither at the horizon uses the interleaved gradient noise formula described by Jorge Jimenez. [Next Generation Post Processing in Call of Duty: Advanced Warfare](https://www.iryoku.com/next-generation-post-processing-in-call-of-duty-advanced-warfare/)

## Libraries supplied by the game

The versions below come from the Vintage Story 1.23.0-pre.3 Windows dependency manifest. The test projects also resolve their library references from the local game installation.

| Component | Use in TerraVista | Upstream owner or attribution and license |
| --- | --- | --- |
| Harmony 2.4.2 (`Lib.Harmony.Thin`, `0Harmony.dll`) | Runtime hooks for native rendering and chunk transitions | Andreas Pardeike. [MIT](https://github.com/pardeike/Harmony/blob/a264a1bf1ce689e4589e8dcc54b1e2818602a90a/LICENSE) |
| Json.NET 13.0.4 (`Newtonsoft.Json`) | Mod configuration | James Newton-King. [MIT](https://github.com/JamesNK/Newtonsoft.Json/blob/4e13299d4b0ec96bd4df9954ef646bd2d1b5bf2a/LICENSE.md) |
| protobuf-net 2.4.9 | Serialization of terrain messages and reading game save data | Marc Gravell. The upstream notice also credits Google for Protocol Buffers. [Apache-2.0 for this version](https://github.com/protobuf-net/protobuf-net/blob/f4bacb1a94/Licence.txt) |
| Microsoft.Data.Sqlite 10.0.13 | World-specific terrain cache and save queries | .NET Foundation and contributors. [MIT](https://github.com/dotnet/efcore/blob/v10.0.13/LICENSE.txt) |
| OpenTK.Graphics 4.9.4 | OpenGL drawing, buffers and in-game measurement | Stefanos Apostolopoulos and the Open Toolkit project. [MIT and upstream notices](https://github.com/opentk/opentk/blob/8d1d462877936922a3989f56aac8c17add824919/LICENSE.md) |
| SQLitePCLRaw 2.1.13 and SQLite (`e_sqlite3`) | SQLite provider and native database engine, also used by the standalone checks | SourceGear, LLC (SQLitePCLRaw). SQLite's authors dedicate the core engine to the public domain. [Wrapper, Apache-2.0](https://github.com/ericsink/SQLitePCL.raw/blob/v2.1.13/LICENSE.TXT) · [SQLite dedication](https://www.sqlite.org/copyright.html) |
| Zstandard (`libzstd`) | Native decompression used when checking game saves | Meta Platforms, Inc. and affiliates. Upstream offers a choice of licenses. [BSD-3-Clause](https://github.com/facebook/zstd/blob/dev/LICENSE) · [GPLv2](https://github.com/facebook/zstd/blob/dev/COPYING) |

## Offline test tool

The optional overview test runs the external **VSRun** launcher from MystiVaid's VintageStory Launcher (MVL). The local test profile supplies the game and the script accepts the runner path through `-VSRun`. MVL credits **Copyright (c) 2025 神麤詭末**. [MVL](https://github.com/scgm0/MVL) · [MIT license](https://github.com/scgm0/MVL/blob/master/LICENSE)

## Design references

The project's design notes cite the following implementations as technical reading. Their upstream licenses apply to the respective projects and to any separately identified third-party material within them.

| Project | Topic | Upstream attribution |
| --- | --- | --- |
| Voxel Tools | Chunk streaming and voxel storage | Marc Gilleron. [Project license](https://github.com/Zylann/godot_voxel/blob/master/LICENSE.md) |
| CDLOD (nickyvanurk) | Terrain LOD selection and transitions | Nick van Urk. [Implementation license](https://github.com/nickyvanurk/cdlod/blob/main/LICENSE) |
| Transvoxel | Mesh transitions between LOD levels | Eric Lengyel. [Implementation license](https://github.com/EricLengyel/Transvoxel/blob/main/LICENSE) |
| meshoptimizer | Mesh simplification and compression | Arseny Kapoulkine. [Project license](https://github.com/zeux/meshoptimizer/blob/master/LICENSE.md) |
| @pmndrs/vdb | Sparse volumes and GPU sampling | Dennis Smolek and Poimandres contributors. [Project license](https://github.com/pmndrs/vdb/blob/main/LICENSE) · [Component notices](https://github.com/pmndrs/vdb/blob/main/THIRD_PARTY.md) |
| WEITER | OpenGL and Vulkan interoperability | laurensanp. [Source and component terms](https://github.com/laurensanp/weiter/blob/main/LICENSE) |
| Jolt Physics | Spatial queries and job scheduling | Jorrit Rouwe. [Project license](https://github.com/jrouwe/JoltPhysics/blob/master/LICENSE) |
| Distant Vistas | Distant terrain and caching in Vintage Story | AliasFactory. [Project license](https://github.com/leroysquad/DistantVistas/blob/main/LICENSE) |

Voxy for Minecraft served as a visual and performance reference. MCRcortex publishes separate terms for that project. [Voxy copyright notice](https://github.com/MCRcortex/voxy/blob/dev/LICENSE.md)
