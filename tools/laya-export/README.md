# Laya ONNX export (build time only)

The decision model runs on the PC with no Python: the official .NET Laya port prepares the text,
and ONNX Runtime runs the model. This folder is the one step that needs Python, and it runs in CI
(`.github/workflows/laya-onnx.yml`), never on the PC.

* `export.py --out DIR`: converts `convaiinnovations/laya` to `laya.onnx` (fp32, exact) and
  `laya.int8.onnx` (int8, fast). It writes `manifest.json` with hashes and measured parity, and
  refuses to publish if the fp32 graph does not match PyTorch or int8 changes a decision.
* `golden.py cases.json > ../../tests/MultiCursor.Decide.Tests/laya-golden.json`: regenerates the
  reference answers the C# parity tests compare against.

Measured on a 4-core cloud VM (Linux):

| Engine | Per decision | vs Python Laya |
|---|---|---|
| Python Laya (PyTorch) | ~350–420 ms | reference |
| .NET Laya (pure managed) | ~550–700 ms | identical probabilities |
| ONNX fp32 | ~400–450 ms | identical (≤0.0006) |
| ONNX int8 | ~135–155 ms | same choices, lower confidence |

The decider runs int8 first and re-decides anything below 0.85 with fp32, so a kept answer is
either confidently fast or exact. GPU (DirectML) numbers have not been measured.
