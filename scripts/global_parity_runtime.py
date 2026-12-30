"""Verify narrow real Rust observations without granting broad parity."""
import hashlib
import json
import re
from pathlib import Path

from realtime_parity_evidence import ROOT, PIN, NAMESPACE, source_revision
from rust_differential_receipt import ASSET, ASSET_SHA256, TAG

CLASS = "RustFileSystemDifferentialTests"
TEST_PATH = f"src/tests/tryAGI.Codex.Tests/{CLASS}.cs"
HEX40 = re.compile(r"[a-f0-9]{40}")
HEX64 = re.compile(r"[a-f0-9]{64}")
EXECUTABLE_SHA256 = "046cfe6da4cb02263537141873d63f8a7b457062aabc4a47d99a08c37ccec51b"

BINARY = "BinaryWriteReadAndOverwriteMatchRust"
DIRECTORY = "DirectoryAndMetadataProjectionMatchRust"
INVALID = "InvalidBase64PreservesExistingFileAndMatchesRustError"
RELATIVE = "RelativePathsAreRejectedWithMatchingError"
COPY = "CopyAndRemoveHaveMatchingEffects"
METHOD_CASES = {
    "fs/readFile": (BINARY, RELATIVE),
    "fs/writeFile": (BINARY, INVALID),
    "fs/createDirectory": (DIRECTORY,),
    "fs/getMetadata": (DIRECTORY,),
    "fs/readDirectory": (DIRECTORY,),
    "fs/copy": (COPY,),
    "fs/remove": (COPY,),
}
THREAD_CLASS = "RustThreadLifecycleDifferentialTests"
MODEL_CLASS = "RustModelCatalogDifferentialTests"
THREAD_MODEL_PATH = "src/tests/tryAGI.Codex.Tests/RustThreadModelDifferentialTests.cs"
NAME = "NamedEmptyThreadResumesBeforeAndAfterRestart"
ARCHIVE = "ArchiveEmptyThreadReadAndRestoreMatchRust"
MODEL = "ExplicitCatalogDisplayOrderDefaultsAndPaginationMatchRust"
TURN_CLASS = "RustTurnLifecycleDifferentialTests"
TURN_PATH = f"src/tests/tryAGI.Codex.Tests/{TURN_CLASS}.cs"
TURN = "TwoCompletedTurnsRetainOrderedHistoryAcrossRestart"
PROVIDER_MODEL_CLASS = "RustProviderModelDifferentialTests"
PROVIDER_MODEL_PATH = f"src/tests/tryAGI.Codex.Tests/{PROVIDER_MODEL_CLASS}.cs"
PROVIDER_MODEL = "ProviderDisplayOrderIsIndependentOfPriorityDefaultAndPagination"
CONTROL_PATH = "src/tests/tryAGI.Codex.Tests/RustTurnControlDifferentialTests.cs"
INTERRUPT_CLASS = "RustTurnInterruptionDifferentialTests"
INTERRUPT = "InterruptBlockedResponseFencesWrongAndRepeatedTurnIdsWithoutReplay"
TOOL_CLASS = "RustToolContinuationDifferentialTests"
TOOL = "CorrelatedDynamicTextResultContinuesExactlyOnceOnBothRuntimes"
MEMORY = ("ExplicitLegacy", "ExplicitCurrent", "ImplicitLegacy", "ImplicitCurrent", "DisabledCurrent")
SUITES = {
    "memory": ("RustMemoryDifferentialTests", TURN_PATH, MEMORY),
    "filesystem": (CLASS, TEST_PATH, (BINARY, DIRECTORY, INVALID, RELATIVE, COPY)),
    "thread-lifecycle": (THREAD_CLASS, THREAD_MODEL_PATH, (NAME, ARCHIVE)),
    "model-catalog": (MODEL_CLASS, THREAD_MODEL_PATH, (MODEL,)),
    "turn-lifecycle": (TURN_CLASS, TURN_PATH, (TURN,)),
    "provider-model-catalog": (PROVIDER_MODEL_CLASS, PROVIDER_MODEL_PATH, (PROVIDER_MODEL,)),
    "turn-interruption": (INTERRUPT_CLASS, CONTROL_PATH, (INTERRUPT,)),
    "tool-continuation": (TOOL_CLASS, CONTROL_PATH, (TOOL,)),
}
SCENARIOS = {("clientRequests", method): ("filesystem", cases)
             for method, cases in METHOD_CASES.items()}
SCENARIOS.update({
    ("clientRequests", "thread/memory/read"): ("memory", MEMORY),
    ("clientRequests", "thread/name/set"): ("thread-lifecycle", (NAME,)),
    ("serverNotifications", "thread/name/updated"): ("thread-lifecycle", (NAME,)),
    ("clientRequests", "thread/archive"): ("thread-lifecycle", (ARCHIVE,)),
    ("clientRequests", "thread/unarchive"): ("thread-lifecycle", (ARCHIVE,)),
    ("serverNotifications", "thread/archived"): ("thread-lifecycle", (ARCHIVE,)),
    ("serverNotifications", "thread/unarchived"): ("thread-lifecycle", (ARCHIVE,)),
    ("clientRequests", "thread/read"): ("thread-lifecycle", (ARCHIVE,)),
    ("clientRequests", "thread/resume"): ("thread-lifecycle", (NAME, ARCHIVE)),
    ("clientRequests", "model/list"): ("model-catalog", (MODEL,)),
    ("clientRequests", "turn/start"): ("turn-lifecycle", (TURN,)),
    ("serverNotifications", "turn/started"): ("turn-lifecycle", (TURN,)),
    ("serverNotifications", "item/started"): ("turn-lifecycle", (TURN,)),
    ("serverNotifications", "item/completed"): ("turn-lifecycle", (TURN,)),
    ("serverNotifications", "turn/completed"): ("turn-lifecycle", (TURN,)),
    ("clientRequests", "turn/interrupt"): ("turn-interruption", (INTERRUPT,)),
    ("serverRequests", "item/tool/call"): ("tool-continuation", (TOOL,)),
})


ADDITIONAL_SCENARIOS = {
    ("clientRequests", "model/list", "provider-model-catalog"): ("provider-model-catalog", (PROVIDER_MODEL,)),
    ("clientRequests", "thread/read", "turn-interruption"): ("turn-interruption", (INTERRUPT,)),
    ("clientRequests", "thread/resume", "turn-interruption"): ("turn-interruption", (INTERRUPT,)),
    ("clientRequests", "turn/start", "memory"): ("memory", MEMORY),
    ("serverNotifications", "turn/completed", "memory"): ("memory", MEMORY),
    ("clientRequests", "turn/start", "tool-continuation"): ("tool-continuation", (TOOL,)),
    ("serverNotifications", "turn/completed", "turn-interruption"): ("turn-interruption", (INTERRUPT,)),
    ("serverNotifications", "turn/completed", "tool-continuation"): ("tool-continuation", (TOOL,)),
}


def validate_runtime_observation(row, entry, evidence, root=ROOT, scenario_scope=None):
    if not isinstance(evidence, dict) or set(evidence) != {
        "lane", "outcome", "csharpCommit", "receipt", "receiptSha256", "cases"
    }:
        raise ValueError("Invalid runtime observation envelope")
    revision = entry.get("reviewedCommit", "")
    if (evidence["lane"] != "rust-runtime-differential" or evidence["outcome"] != "passed"
            or evidence["csharpCommit"] != revision or not HEX40.fullmatch(revision)):
        raise ValueError("Runtime observation revision or lane differs from reviewed mapping")
    key = (row.get("direction"), row.get("method"))
    scenario = SCENARIOS.get(key) if scenario_scope is None else ADDITIONAL_SCENARIOS.get((*key, scenario_scope))
    if scenario is None:
        raise ValueError("No independently reviewed Rust differential scenario for this RPC")
    scope, methods = scenario
    cls, test_path, suite_cases = SUITES[scope]
    expected_tests = {f"{test_path}::{cls}.{method}" for method in methods}
    expected_cases = {NAMESPACE + cls + "." + method for method in methods}
    all_cases = {NAMESPACE + cls + "." + method for method in suite_cases}
    if set(entry["test"]) != expected_tests:
        raise ValueError("Runtime observation test references do not match the reviewed RPC")
    if not isinstance(evidence["cases"], list) or len(evidence["cases"]) != len(expected_cases) or set(evidence["cases"]) != expected_cases:
        raise ValueError("Runtime observation must identify exactly the applicable scenarios")
    location = evidence["receipt"]
    if not isinstance(location, str) or not HEX64.fullmatch(evidence["receiptSha256"]):
        raise ValueError("Runtime receipt path or digest is invalid")
    path = (root / location).resolve()
    if not path.is_relative_to((root / "docs/global-parity-evidence").resolve()) or path.suffix != ".json" or not path.is_file():
        raise ValueError("Missing checked-in differential receipt")
    raw = path.read_bytes()
    if hashlib.sha256(raw).hexdigest() != evidence["receiptSha256"]:
        raise ValueError("Differential receipt digest mismatch")
    receipt = json.loads(raw)
    if (receipt.get("schemaVersion") != 1 or receipt.get("lane") != "rust-runtime-differential"
            or receipt.get("scope") != scope or receipt.get("platform") != "linux-x64"
            or receipt.get("upstreamCommit") != PIN or receipt.get("upstreamRelease") != TAG
            or receipt.get("releaseAsset") != ASSET or receipt.get("releaseAssetSha256") != ASSET_SHA256
            or receipt.get("rustExecutableSha256") != EXECUTABLE_SHA256
            or receipt.get("rustVersion") != "codex-cli 0.180.0"
            or receipt.get("csharpCommit") != revision
            or not HEX64.fullmatch(receipt.get("sourceTree", ""))
            or not HEX64.fullmatch(receipt.get("artifactSha256", ""))):
        raise ValueError("Differential receipt provenance or executable identity differs")
    if (receipt.get("acceptanceEligible") is not True or receipt.get("networkNamespaceIsolated") is not True
            or receipt.get("sourceCleanAtStart") is not True or receipt.get("sourceCleanAtEnd") is not True
            or receipt.get("sourceTreeAtEnd") != receipt["sourceTree"]
            or receipt.get("diagnostic") is not None or receipt.get("exitCode") != 0):
        raise ValueError("Differential run is diagnostic only, unisolated, dirty, incomplete or failed")
    cases = receipt.get("cases")
    if not isinstance(cases, dict) or set(cases) != all_cases:
        raise ValueError("Expected the complete independently reviewed differential suite")
    if any(case.get("method") != name or case.get("outcome") != "Passed" for name, case in cases.items()):
        raise ValueError("Differential suite contains a failed, skipped or mismatched test case")
    if source_revision(revision)[1] != receipt["sourceTree"]:
        raise ValueError("Differential source tree differs from the immutable tested commit")
    return receipt["sourceTree"]
