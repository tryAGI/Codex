#!/usr/bin/env python3
"""Run the independently selected credential-free cross-domain tests using shared receipts."""
import argparse
import json
from pathlib import Path
from realtime_parity_evidence import NAMESPACE, run

# Local fixtures only. No provider, process launch or account credentials.
HISTORY_CLASSES = (
    "CodexRolloutTraceTests", "CodexRolloutReaderTests", "CodexRolloutRecordTests",
    "CodexRolloutZstandardTests", "CodexRustRolloutImportTests", "CodexCompactionProvenanceTests",
    "CodexMemoryPolicyTests", "CodexMemoryJobsTests", "CodexMemoryBackendTests",
    "CodexMemoryStage1OutputTests",
)

# Native evidence for the pinned rollout-trace acceptance cases. These checks
# establish execution only. Equivalence still requires an independent review.
TRACE_METHODS = {
    "RetryUsesIdentityEvenWhenAcceptancePrecedesCompletion": 1,
    "LateResponseBindsOnlyToCheckpointInput": 1,
    "CompactionSeparatesIdenticalWireIdsFromMarkerAndSubsequentRequest": 1,
    "ForkPrefillHasNoParentSamplingIdentity": 1,
    "FirstAcceptanceWinsAcrossClockRegressionAndMetadataIsLocal": 1,
    "RejectsManifestMismatch": 4,
    "AcceptedToolSurvivesAndReusesStrippedIdentity": 2,
}


CLASSES = (
    *HISTORY_CLASSES,
    "ThreadRpcTests", "AppServerProtocolCatalogTests", "CodexAppServerClientTests",
    "ThreadDeletionTests", "ThreadReadStateTests", "ThreadCompactionCheckpointTests",
    "AppServerModelSchemaTests", "AppServerThreadLifecycleContractTests",
    "AppServerWorkspaceContractTests", "AppServerRealtimeContractTests",
    "AppServerRequestContractTests", "AppServerGeneratedContractTests",
    "CodexAccountRateLimitsTests", "CodexModelCatalogTests",
    "CodexToolRegistryTests", "CodexFileSystemTests",
    "ThreadArchiveStoreTests", "CodexModelCatalogRpcTests",
    "CodexPermissionProfileCatalogTests", "CodexMcpClientTests",
    "CodexMcpConnectionPoolTests", "CodexMcpHttpTransportTests",
    "CodexToolRequestLedgerTests", "CodexAsyncUserMessageTests",
    "CodexAccountRpcTests", "CodexConfigurationReadRpcTests",
    "CodexApprovalRpcBridgeTests", "CodexReviewRpcTests",
    "CodexHookRuntimeTests", "CodexSkillCatalogTests",
    "CodexMcpModernTests", "CodexFileSearchTests", "ThreadGoalTests",
)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--host-admission", action="store_true")
    args = parser.parse_args()
    output = args.output.resolve()
    status = run(output, args.host_admission, offline_classes=CLASSES, scope="global")
    if status:
        return status
    cases = json.loads(output.read_text(encoding="utf-8"))["cases"]
    passed = {}
    suites = set()
    for case in cases.values():
        owner, _, method = case["method"].removeprefix(NAMESPACE).rpartition(".")
        if owner not in HISTORY_CLASSES or case["outcome"] != "Passed":
            continue
        suites.add(owner)
        if owner == "CodexRolloutTraceTests":
            passed[method] = passed.get(method, 0) + 1
    missing = sorted(set(HISTORY_CLASSES) - suites)
    incomplete = sorted(name for name, count in TRACE_METHODS.items() if passed.get(name, 0) < count)
    if missing or incomplete:
        raise ValueError(f"Missing history suites {missing} or incomplete rollout scenarios {incomplete}")
    print(f"Verified {len(suites)} history and memory suites, {sum(passed.values())} rollout trace cases")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
