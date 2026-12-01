# ECS 的 C++ 核心：对照数据与程序

`main` 的旧实现（全 TypeScript）是 `5102003a`；试验过程在 `wasm-ecs` 分支（含 TypeScript 备用路径），最后合并的实现见 ADR-0073。

- `flecs/`：Flecs 4.2.0 的测速程序（原生与 WASM）、引擎一侧的 `icicle/bench.mts`，`full.txt`、`res.json` 是当时的结果。
- `ecs/`：`full2.txt`、`full3.txt`、`full3-wasm.txt` 是各轮旧结果；`fuzz2.mts` 随机改动结构并给出摘要，`gen-digest.mts` 给出 `ecs-random.test.ts` 的期望值，`dig-base.json` 是旧实现给的。
- `v2/`：`bench.cpp` 是纯 C++ 的测速（System 也是 C++），`run5.py` 跑全部对照；`full5.txt`、`full6.txt`、`res5*.json` 是结果。`hash.mts`、`tf.mts` 核对逐位相同。
- `native/`：同一份 `ecs.cpp` 编成 Node 插件，与 WASM 对照（`full4.txt`）。
- `review/`、`review2/`：独立审查时重现问题的程序。

- `core/`：合并后的实现（`ecs-core` 分支）对旧实现与 Flecs 的结果（`run6.out`、`res6.json`），`fuzz6.mts` 带跟踪 Component 与 ChildOf 的随机对照（12 000 多组逐位相同），`mut.py`、`mutc.py` 故意改坏代码看测试抓不抓得住。
- `review3/`、`review3b/`（三家浏览器）、`review4/`：合并前后几轮审查的程序。

程序里的路径是当时机器上的 `~/.cache/icicle-*`。
