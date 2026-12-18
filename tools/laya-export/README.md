# Laya tools (offline)

C#, like the rest. The daemon never runs these.

```bash
dotnet run --project tools/laya-export -- onnx --out out
dotnet run --project tools/laya-export -- golden --out golden.json
dotnet run --project tools/laya-export -- rows decisions.jsonl rows.jsonl
```

* `onnx` writes the checkpoint as `laya.onnx` (fp32, exact), building the graph straight from the weights
  (`LayaGraph.cs`). It then asks it every judgment in `cases.json`, alone and as a batch, and writes nothing
  unless the .NET Laya engine gives the same answers. `manifest.json` has the hash and the measured
  difference. The `laya-onnx` CI workflow runs this, then the parity tests on the result.
* `golden` writes the .NET engine's answers to `cases.json`. The committed `laya-golden.json` came from the
  original PyTorch model; keep it while the checkpoint and the prompt stay the same.
* `rows` turns the daemon's learning log into training rows: only decisions that turned out right.

`onnx` and `golden` download the checkpoint (about 843 MB) unless given `--checkpoint DIR`.

There is no int8 export. Laya does not quantize safely: every variant tried changed decisions, on the CI
runner (1 of 5, at high confidence) and elsewhere. The decider still checks any int8 file it finds against the
exact model before using it.

Measured on a 4-core cloud VM (Linux):

| Engine | Per decision | vs the original |
|---|---|---|
| Original Laya (PyTorch) | ~350–420 ms | reference |
| .NET Laya (pure managed) | ~550–700 ms | identical probabilities |
| ONNX fp32 | ~400–450 ms | identical (≤0.0006) |
| ONNX int8 (not used) | ~135–155 ms | changed decisions on some CPUs |

GPU (DirectML) numbers have not been measured.
