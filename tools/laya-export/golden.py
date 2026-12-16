"""Regenerates tests/ClaudeSkydive.Decide.Tests/laya-golden.json from the Python reference."""
import json, sys
import laya

CASES = json.load(open(sys.argv[1] if len(sys.argv) > 1 else "cases.json"))
NONE = ("none", "do nothing: the judgment does not call for any of these actions, or is unclear")
agent = laya.Agent()
out = []
for c in CASES:
    opts = {k: v for k, v in c["options"].items() if k != "none"}
    opts[NONE[0]] = NONE[1]
    state = "Judgment: " + c["state"].replace("Judgment: ", "").strip()
    q = {"action": {"type": "choice", "instructions": "Which action carries out this judgment?", "criteria": opts}}
    a = agent.predict(state, q)["answers"]["action"]
    out.append({"state": state, "options": [[k, v] for k, v in opts.items()], "choice": a["choice"], "probabilities": a["probabilities"]})
json.dump(out, sys.stdout, indent=1)
