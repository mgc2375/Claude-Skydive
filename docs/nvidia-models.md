# Which NVIDIA models the layer uses, and why

Measured on 2026-12-17 with `tools/nvidia-probe`, on the free tier of build.nvidia.com. The test
screens are a Revit-like window (1920x1080) with a save dialog, door tags near grid lines, a
properties panel, a warning icon and a rotated revision label, plus the same screen with the dialog
closed and a value changed. Every answer has a known right position or value.

Of the 33 models on the key, 6 chat models accepted images. The rest refused images, were
unavailable (404) or timed out (30 s).

| model | describe | locate (of 5) | locate time | checks (of 4) | check time |
|---|---|---|---|---|---|
| nvidia/nemotron-3.5-super-vl-120b-a12b | exact, complete, 2.4 s | 5 | 1.4 s | 4 | 1.7 s |
| qwen/qwen4-35b-a3b | exact, complete, 2.1 s | 5 | 4.7 s | 4 | 1.6 s |
| nvidia/nemotron-3.5-bolt-e4b | too terse, 1.2 s | 0 | 1.0 s | 4 | 1.1 s |
| thinkingmachines/inkling-2-mini | 1.7 s | 2 | 2.3 s | 3 | 1.6 s |
| nvidia/nemotron-3-nano-omni-30b-a3b-reasoning | 2.2 s | 2 | 0.9 s | 3 | 0.8 s |
| thinkingmachines/inkling-2-small | timed out | 0 | 27 s | 3 | 18 s |

For reading text (NVIDIA's OCR services, on ai.api.nvidia.com):

| service | result |
|---|---|
| baidu/paddleocr | 28 lines in 1.0 s, every value right, rotated text read |
| nvidia/nemotron-ocr-v1 | 23 lines in 0.6 s, misread "FD30S", "Level", "doors" |
| nvidia/nemoretriever-ocr-v1 | retired on 2026-05-18 (410 Gone) |

## Defaults

- **Describe** (screen changes in words): `nemotron-3.5-super-vl-120b-a12b`. It quotes every value
  exactly and runs in the background, so 2.4 s is hidden behind the brain's own thinking.
- **Locate** (find something by description): `nemotron-3.5-super-vl-120b-a12b`. It found 5 of 5 at
  about 1.4 s. qwen4 is as accurate but takes 4.7 s.
- **Check** (is a statement true?): `nemotron-3.5-bolt-e4b`. It got 4 of 4 right at 1.1 s, the fastest
  of all; its descriptions are too short to use for describing.
- **Read:** `baidu/paddleocr`, then `nvidia/nemotron-ocr-v1`.

## Things the client does because of what was measured

- **Thinking off:** it sends `chat_template_kwargs.enable_thinking = false`. Otherwise reasoning
  models spend the whole answer budget thinking (314 of 345 tokens on a yes/no question) and return
  nothing. A model that refuses the switch is asked again without it, with more room.
- **No `top_p`:** some models fix it and reject any value (kimi-k3.1-pro).
- **Retries:** a 429 (rate limit) or 503 (queue full) is waited out once. Requests are spaced to stay
  under 35 a minute.

Kimi (`moonshotai/kimi-k3.1-pro`) could not be measured: its queue was full (503). Re-run the probe
to include it:

```
NVIDIA_API_KEY=... dotnet run --project tools/nvidia-probe -- <folder with a.png, b.png, truth.json> kimi
```

Catalogs change: any role can be pinned in `nvidia.json`, for example
`{"models": {"describe": "qwen/qwen4-35b-a3b"}}`.
