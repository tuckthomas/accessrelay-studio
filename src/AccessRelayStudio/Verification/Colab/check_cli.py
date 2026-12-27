"""Stage 1 diagnostics only. No runtime creation, session changes or purchase commands."""

import argparse
from decimal import Decimal
from getpass import getpass
from importlib.metadata import PackageNotFoundError, version
import json
from pathlib import Path
import re
import subprocess
import sys

PIN = "0.8.1"
USAGE = re.compile(
    r"Current balance:\s*(\d+(?:\.\d+)?) compute units\s+"
    r"Usage rate:\s*(\d+(?:\.\d+)?)/hr\s+Active assignments:\s*(\d+)"
)


def parse_usage(text):
    match = USAGE.fullmatch(text.strip())
    if not match:
        return None
    balance, rate, assignments = match.groups()
    return Decimal(balance), Decimal(rate), int(assignments)


def matches_account(text, expected):
    emails = re.findall(r"(?m)^Email:[ \t]*(\S+)[ \t]*$", text)
    providers = re.findall(r"(?m)^Auth provider:[ \t]*(\S+)[ \t]*$", text)
    return providers == ["oauth2"] and emails == [expected] and "@" in expected


def check_samples():
    fixtures = json.loads(Path(__file__).with_name("cli-fixtures.json").read_text(encoding="utf-8"))
    if fixtures["cliVersion"] != PIN or not fixtures["synthetic"]:
        raise SystemExit("Fixture version or origin mismatch")
    for case in fixtures["cases"]:
        # Never execute a command from a fixture. Error text is illustrative, not a parser contract.
        if case["exitCode"]:
            if not case["stderr"] or case["expected"] == "ValidAccountUsage":
                raise SystemExit("Invalid failure fixture")
            continue
        usage = parse_usage(case["stdout"])
        outcome = "UsageUnknown" if usage is None else "InsufficientUnits" if usage[0] == 0 else "ValidAccountUsage"
        if case["command"] != "usage" or outcome != case["expected"]:
            raise SystemExit("Unexpected fixture result")
    user = "sample@example.invalid"
    identity = f"Auth provider: oauth2\nEmail: {user}"
    if (not matches_account(identity, user) or matches_account(identity, "other@example.invalid")
            or matches_account(identity.replace("oauth2", "adc"), user)):
        raise SystemExit("Account verification failed")
    print("PASS synthetic CLI cases and account matching. No sign-in or VM requested.")


def check_account():
    if sys.platform not in {"linux", "darwin"}:
        raise SystemExit("Blocked: the pinned CLI requires Linux or macOS.")
    if sys.prefix == sys.base_prefix:
        raise SystemExit("Use a dedicated virtual environment.")
    cli = Path(sys.prefix) / "bin" / "colab"
    try:
        if version("google-colab-cli") != PIN or not cli.is_file():
            raise SystemExit("Pinned CLI missing from this environment.")
    except PackageNotFoundError:
        raise SystemExit("Install the pinned CLI in the isolated environment.") from None

    def read(action):
        if action not in {"usage", "sessions", "whoami"}:
            raise SystemExit("Unsupported diagnostic.")
        try:
            result = subprocess.run([str(cli), "--auth", "oauth2", action], capture_output=True,
                                    text=True, encoding="utf-8", timeout=90, check=False)
        except (OSError, UnicodeError, subprocess.TimeoutExpired):
            raise SystemExit(f"{action} did not return usable output.") from None
        if result.returncode:
            raise SystemExit(f"{action} failed. Check local sign-in and CLI version.")
        return result.stdout

    if not sys.stdin.isatty():
        raise SystemExit("Run this check interactively after signing in with the CLI.")
    expected = getpass("Subscriber email for local comparison (hidden): ").strip()
    if not matches_account(read("whoami"), expected):
        raise SystemExit("Identity or OAuth mode could not be confirmed.")
    usage = parse_usage(read("usage"))
    if usage is None:
        raise SystemExit("Unknown CLI usage format. Check output locally.")
    read("sessions")  # Never print session names, paths or URLs.
    print(f"OAuth identity matched. Account CU: {usage[0]}, CU/hour: {usage[1]}, assignments: {usage[2]}.")
    print("Session listing succeeded. Verify included allowance separately. No runtime requested.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check-account", action="store_true", help="Use an already authenticated CLI.")
    options = parser.parse_args()
    check_samples()
    if options.check_account:
        check_account()
