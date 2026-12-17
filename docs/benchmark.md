# Claude-Skydive benchmark

Run 2026-12-17 12:40 UTC on Ubuntu 24.04.5 LTS, 4 CPU threads, X64, .NET 10.0.16. No GPU.

**Measured** = timed in this run. **Estimated** = brain (Claude) turns x 3 s per turn, the one thing this machine cannot run.

## End to end: "set Width to 926 in every app's Type Properties dialog"

Each app: press Edit, wait for its dialog (opens after 200 ms), set Width, press OK, wait for it to close (100 ms).
Simulated desktop, 30 frames/s of eyes, real arbiter, board, playbooks and UI events.

| apps | way | brain turns | images sent to the brain (tokens) | local time (measured) | total with brain turns (estimated) | vs classic |
|---|---|---|---|---|---|---|
| 4 | classic computer use: one action per turn, a screenshot each turn | 20 | 36,860 | 1.76 s | 61.8 s | - |
| 4 | board + playbooks, 4 hands on the shared cursor | 3 | 6,000 | 0.61 s | 9.6 s | 6.4x faster |
| 4 | board + playbooks, 8 hands through accessibility | 3 | 6,000 | 0.36 s | 9.4 s | 6.6x faster |
| 4 | the same + NVIDIA digests (the result look needs no image) | 3 | 3,000 | 0.36 s | 9.4 s | 6.6x faster |
| 8 | classic computer use: one action per turn, a screenshot each turn | 40 | 73,720 | 3.47 s | 123.5 s | - |
| 8 | board + playbooks, 4 hands on the shared cursor | 3 | 6,000 | 1.04 s | 10.0 s | 12.3x faster |
| 8 | board + playbooks, 8 hands through accessibility | 3 | 6,000 | 0.35 s | 9.4 s | 13.2x faster |
| 8 | the same + NVIDIA digests (the result look needs no image) | 3 | 3,000 | 0.35 s | 9.4 s | 13.2x faster |
| 8 | 8 hands through accessibility, each job decided by Laya on this CPU (8/8 done) | 3 | 6,000 | 1.39 s | 10.4 s | - |

The brain's turns dominate. The board's local time is mostly the apps' own 200 ms + 100 ms dialog delays, run side by side.

## Reactions (measured)

- A pre-posted job acts **under 1 ms** after its dialog appears (no brain turn in between). Dialog to Width set: 28 ms.
- A playbook's wait ends **12 ms** after a 300 ms dialog opens (it reacts to the UI event itself, not to polling).

## Parts (measured on this machine)

| part | median | notes |
|---|---|---|
| one real-cursor click, end to end through the arbiter | 27.5 ms | 12 ms button hold + 15 ms settle by default; hands queue for it |
| one accessibility action (set a field) | 16.0 ms | + the app's own answer time (simulated 5 ms); 8 at once took 17 ms |
| eyes: change detection per frame (960x540) | 1.63 ms | at 15 frames/s that is 2.4% of one core |
| find a remembered icon on a 1920x1080 screen | 18.3 ms | coarse-to-fine image matching |
| plan a look's close-ups | 0.012 ms | |
| decision model (Laya, laya fp32 (cpu)): 1 job | 121 ms | CPU only here; loaded in 3668 ms |
| decision model: 8 jobs in one batch | 791 ms | 99 ms per job; a GPU (DirectML / Core ML) is expected to be many times faster |

## NVIDIA layer (measured live, free tier)

| role | median | runs |
|---|---|---|
| describe a screen (nvidia/nemotron-3.5-super-vl-120b-a12b) | 2910 ms | 3 of 3 |
| locate by description (nvidia/nemotron-3.5-super-vl-120b-a12b) | 1255 ms | 3 of 3 |
| check a statement (nvidia/nemotron-3.5-bolt-e4b) | 941 ms | 3 of 3 |
| read text (baidu/paddleocr) | 395 ms | 3 of 3 |

## Not measured here

- Real Windows / macOS capture, OCR, clicks into apps and the accessibility round trip: they need the real machine (`skydived --selftest` prints them).
- The brain's own turn: estimated at 3 s (look, think, answer). Re-run with `--turn-seconds N` to see other values.

## Running it

```
cd tools/benchmark
dotnet run -c Release -- ../../docs/benchmark.md                      # end to end + parts
LAYA_CHECKPOINT=<model dir> LAYA_ONNX_DIR=<onnx dir> dotnet run -c Release -- out.md   # + the decision model
NVIDIA_API_KEY=nvapi-... dotnet run -c Release -- out.md --nvidia <folder with a.png>  # + the NVIDIA layer
dotnet run -c Release -- out.md --turn-seconds 6                       # a slower brain
```

The test screen for `--nvidia` is made by `tools/nvidia-probe/shoot.js` (Playwright).
