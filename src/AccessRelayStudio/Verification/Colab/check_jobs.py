"""Offline check of the published v1 job schema. Requires Python jsonschema."""
import json
from pathlib import Path

from jsonschema import Draft202012Validator


def main():
    here = Path(__file__).resolve().parent
    schema = here.parents[3] / "docs/development/colab-job-v1.schema.json"
    definition = json.loads(schema.read_text(encoding="utf-8"))
    Draft202012Validator.check_schema(definition)
    validator = Draft202012Validator(definition)
    cases = json.loads((here / "sample-jobs.json").read_text(encoding="utf-8"))
    expected = {branch["properties"]["workload"]["const"] for branch in definition["oneOf"]}
    if {job["workload"] for job in cases} != expected:
        raise ValueError("Each published workload needs a sample")

    count = 0
    for job in cases:
        validator.validate(job)
        validator.validate({key: value for key, value in job.items() if key != "fallback"})
        first = job["inputs"][0]
        for change in [
            {"schemaVersion": 2}, {"workload": "VoiceCloning"}, {"fallback": "Paid"},
            {"recipeId": "../recipe.py"}, {"command": "unapproved"}, {"outputs": []},
            {"inputs": []}, {"inputs": [first, first]}, {"inputs": [dict(first, path="file")]},
            {"inputs": [dict(first, kind="ReferenceAudio")]}, {"inputs": [dict(first, sha256="bad")]},
            {"limits": dict(job["limits"], maxComputeUnits=0)},
            {"limits": dict(job["limits"], maxDuration="00:00:00")},
        ]:
            if validator.is_valid(job | change):
                raise ValueError(f"Accepted invalid {job['workload']} field {next(iter(change))}")
            count += 1

    print(f"PASS Colab job schema: {len(cases)} workloads, optional fallback and {count} invalid manifests.")


if __name__ == "__main__":
    main()
