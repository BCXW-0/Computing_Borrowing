# Check the exact original plaintext binding in both offline Python consumers.
from pathlib import Path
import sys
sys.path.insert(0, str(Path(__file__).resolve().parents[1]/"tools"/"FileLab"))
from verify_field import verify
from check_return import check


def expect_rejected(folder):
    for verify_case in (verify, check):
        try:
            verify_case(folder)
        except ValueError as exc:
            if "owner evidence" not in str(exc):
                raise
        else:
            raise AssertionError("unbound return")


if __name__ == "__main__":
    root = Path(sys.argv[1])
    # This script only examines the test fixture; PowerShell injects the faults.
    expect_rejected(root)
