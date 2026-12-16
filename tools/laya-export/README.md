# Laya ONNX export (build time only)

The decision model runs on the PC with no Python: the official .NET Laya port prepares the text,
and ONNX Runtime runs the model. This folder is the one step that needs Python, and it runs in CI
(`.github/workflows/laya-onnx.yml`), never on the PC.

* `export.py --out DIR`: converts `convaiinnovations/laya` to `laya.onnx` (fp32, exact). It
  writes `manifest.json` with hashes and measured parity, and refuses to publish if the graph does
  not match PyTorch.
* `--int8` also tries a dynamic int8 model. It is not published by default. Every variant tried
  changed decisions:
  * on the CI runner, 1 of 5, at high confidence
  * here, with per-channel, reduced-range and feed-forward-only variants, 1 of 7 and in the
    startup probes

  Laya does not quantize safely this way.
* `golden.py cases.json > ../../tests/ClaudeSkydive.Decide.Tests/laya-golden.json`: regenerates the
  reference answers the C# parity tests compare against.

Measured on a 4-core cloud VM (Linux):

| Engine | Per decision | vs Python Laya |
|---|---|---|
| Python Laya (PyTorch) | ~350–420 ms | reference |
| .NET Laya (pure managed) | ~550–700 ms | identical probabilities |
| ONNX fp32 | ~400–450 ms | identical (≤0.0006) |
| ONNX int8 (not used) | ~135–155 ms | changed decisions on some CPUs |

GPU (DirectML) numbers have not been measured.
