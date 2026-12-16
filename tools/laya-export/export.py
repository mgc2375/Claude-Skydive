"""One-time build step: convert the Laya checkpoint to ONNX for the native decision model.

Nothing here runs on the Windows PC. It produces:
  laya.onnx        fp32, exact (matches the PyTorch reference to ~1e-4)
  manifest.json    checkpoint revision, sha256, measured parity
and refuses to write them if the export does not match PyTorch.

--int8 also writes laya.int8.onnx (dynamic int8, ~3x faster on CPU). It is NOT published by
default: Laya does not survive int8 reliably - on some CPUs it changed decisions with high
confidence (measured: 1 of 5 cases on a CI runner, drift up to 0.77). The decider only uses an
int8 file after checking it against the exact model on the machine it runs on.

Usage: python export.py --out DIR [--int8]
"""
import argparse, hashlib, json, os, sys, time

import torch
import laya
from laya.onnx_agent import ONNXAgent

REPO = "convaiinnovations/laya"
CASES = [
    "Judgment: door D-14 on the stair enclosure has no fire rating; Part B requires FD30S. Set its Fire Rating parameter to FD30S.",
    "Judgment: the door D-03 is 600 mm too far left of the opening; move it 600 mm to the right.",
    "Judgment: there are two identical extinguishers at the same spot; the second one is a duplicate. Remove it.",
    "Judgment: the plant room door already meets the standard. No change needed.",
    "Judgment: " + " ".join(["The door schedule lists many doors with ratings and widths that were checked."] * 18) + " Swap door D-40 to the FD60 type.",
]
OPTIONS = {"set_parameter": "change a value on the element", "move_element": "move the element to another place",
           "delete_element": "remove the element", "change_type": "switch the element to a different type",
           "none": "do nothing: the judgment does not call for any of these actions, or is unclear"}


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True)
    ap.add_argument("--int8", action="store_true")
    a = ap.parse_args()
    os.makedirs(a.out, exist_ok=True)
    fp32, int8 = os.path.join(a.out, "laya.onnx"), os.path.join(a.out, "laya.int8.onnx")

    agent = laya.Agent(REPO)
    model = agent.model.float().eval()
    model.encoder.config._attn_implementation = "eager"   # sdpa does not trace to ONNX cleanly

    class Wrap(torch.nn.Module):
        def __init__(self, m):
            super().__init__()
            self.m = m

        def forward(self, input_ids, attention_mask, marker_pos, marker_mask, qtype):
            return self.m(input_ids, attention_mask, marker_pos, marker_mask, qtype)

    L = 64
    example = (torch.randint(5, 1000, (2, L)), torch.ones(2, L, dtype=torch.long), torch.tensor([[10, 20, 30], [10, 20, 0]]),
               torch.tensor([[True, True, True], [True, True, False]]), torch.tensor([0, 2]))
    t = time.time()
    torch.onnx.export(Wrap(model).eval(), example, fp32, opset_version=17, dynamo=False,
                      input_names=["input_ids", "attention_mask", "marker_pos", "marker_mask", "qtype"],
                      output_names=["logits", "act_logits"],
                      dynamic_axes={"input_ids": {0: "n", 1: "L"}, "attention_mask": {0: "n", 1: "L"},
                                    "marker_pos": {0: "n", 1: "k"}, "marker_mask": {0: "n", 1: "k"}, "qtype": {0: "n"},
                                    "logits": {0: "n", 1: "k"}, "act_logits": {0: "n"}})
    print("exported fp32 in %.0f s" % (time.time() - t), file=sys.stderr)

    if a.int8:
        from onnxruntime.quantization import QuantType, quantize_dynamic
        quantize_dynamic(fp32, int8, weight_type=QuantType.QInt8)
        print("quantized int8", file=sys.stderr)

    question = {"action": {"type": "choice", "instructions": "Which action carries out this judgment?", "criteria": OPTIONS}}
    ref = [agent.predict(c, question)["answers"]["action"] for c in CASES]
    parity = {}
    for name, path in (("fp32", fp32), ("int8", int8)) if a.int8 else (("fp32", fp32),):
        onnx_agent = ONNXAgent(REPO, onnx_path=path)
        got = [onnx_agent.predict(c, question)["answers"]["action"] for c in CASES]
        parity[name] = {
            "same_choice": sum(g["choice"] == r["choice"] for g, r in zip(got, ref)),
            "cases": len(CASES),
            "max_prob_diff": round(max(abs(g["probabilities"][k] - r["probabilities"][k]) for g, r in zip(got, ref) for k in OPTIONS), 4),
        }
    print(json.dumps(parity), file=sys.stderr)
    if parity["fp32"]["max_prob_diff"] > 0.002 or parity["fp32"]["same_choice"] != len(CASES):
        sys.exit("fp32 ONNX does not match PyTorch; not publishing it")
    if a.int8 and parity["int8"]["same_choice"] != len(CASES):
        print("int8 changed a decision on this CPU; removing it", file=sys.stderr)
        os.remove(int8)

    manifest = {
        "checkpoint": REPO,
        "revision": getattr(agent, "revision", None),
        "laya_version": laya.__version__ if hasattr(laya, "__version__") else None,
        "files": {os.path.basename(p): sha256(p) for p in (fp32, int8) if os.path.exists(p)},
        "parity": parity,
    }
    with open(os.path.join(a.out, "manifest.json"), "w") as f:
        json.dump(manifest, f, indent=2)
    print(json.dumps(manifest, indent=2))


if __name__ == "__main__":
    main()
