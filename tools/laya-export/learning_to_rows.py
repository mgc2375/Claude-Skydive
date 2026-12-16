"""Turns the daemon's learning log into training rows for fine-tuning Laya on this PC's own work.

Offline only (like the ONNX export); nothing here runs in the daemon.

    python learning_to_rows.py %LOCALAPPDATA%\\ClaudeSkydive\\live\\learning\\decisions.jsonl rows.jsonl

A decision becomes a row when its job ended "done" with the option the model chose (the choice
worked) or "skipped" with "none" (doing nothing was right). Rows are written as
{"state", "question": {"type": "choice", "instructions", "criteria"}, "label"}. That is the shape
of Laya's own typed questions. Check it against laya.train's input format (TrainConfig, JSONL)
before training: that format was not verified when this was written.
"""
import json
import sys

INSTRUCTIONS = "Which action carries out this judgment?"


def main(src, dst):
    decisions, outcomes = {}, {}
    with open(src, encoding="utf-8") as f:
        for line in f:
            row = json.loads(line)
            if "outcome" in row:
                outcomes[row["job"]] = row
            elif "choice" in row:
                decisions[row["job"]] = row
    kept = 0
    with open(dst, "w", encoding="utf-8") as out:
        for job, d in decisions.items():
            o = outcomes.get(job)
            if not o:
                continue
            good = (o["outcome"] == "done" and o.get("chosen") == d["choice"]) or (o["outcome"] == "skipped" and d["choice"] == "none")
            if not good:
                continue
            criteria = {opt["name"]: opt.get("description") or "" for opt in d["options"]}
            out.write(json.dumps({"state": d["state"], "question": {"type": "choice", "instructions": INSTRUCTIONS, "criteria": criteria},
                                  "label": d["choice"]}, ensure_ascii=False) + "\n")
            kept += 1
    print(f"{kept} training row(s) from {len(decisions)} decision(s)")


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
