#!/usr/bin/env python3
"""Generate the remaining typed App Server client requests and notifications from the packaged schema."""
import argparse
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
LIB = ROOT / "src/libs/tryAGI.Codex"
OUTPUT = LIB / "CodexAppServerContracts.g.cs"
PREFIX = "CodexAppServer"
# protocol/common.rs dispatch names and response aliases that cannot be inferred from params.
EMPTY = {
    "memory/reset": "MemoryReset",
    "rollout/compress": "RolloutCompress",
    "account/gatewayOAuth/cancel": "GatewayOAuthCancel",
    "remoteControl/status/read": "RemoteControlStatusRead",
    "config/mcpServer/reload": "McpServerRefresh",
    "windowsSandbox/readiness": "WindowsSandboxReadiness",
    "account/logout": "LogoutAccount",
    "account/workspaceMessages/read": "GetWorkspaceMessages",
    "externalAgentConfig/import/readHistories": "ExternalAgentConfigImportHistoriesRead",
    "configRequirements/read": "ConfigRequirementsRead",
}
NAMES = {
    "thread/search/stream": "ThreadSearchStream",
    "thread/search/stream/cancel": "ThreadSearchStreamCancel",
    "mcpServerStatus/list": "McpServerStatusList",
    "thread/environment/connected": "ThreadEnvironmentConnected",
    "thread/environment/disconnected": "ThreadEnvironmentDisconnected",
    "modelProvider/authRecoveryStarted": "ModelProviderAuthRecoveryStarted",
    "modelProvider/authRecoveryCompleted": "ModelProviderAuthRecoveryCompleted",
}
RESULTS = {
    "accountSession/list": "AccountSessionsResponse",
    "config/value/write": "ConfigWriteResponse",
    "config/batchWrite": "ConfigWriteResponse",
}


def member(name):
    return "".join(part[0].upper() + part[1:] for part in name.split("_") if part)


def nullable(field):
    return isinstance(field, dict) and ("null" in (field.get("type") or []) or
                                        {"type": "null"} in field.get("anyOf", []))


def wire_type(field, definitions):
    # Preserve unconstrained JSON and nested unions including extension fields.
    if not isinstance(field, dict):
        return "JsonElement"
    if "$ref" in field:
        target = definitions
        for part in field["$ref"].removeprefix("#/definitions/").split("/"):
            target = target[part]
        if target.get("type") == "string" or all(
                v.get("type") == "string" for v in (target.get("oneOf") or [{}])):
            return "string"
        return "JsonElement"
    for key in ("allOf", "anyOf"):
        if key in field:
            variants = [v for v in field[key] if v.get("type") != "null"]
            return wire_type(variants[0], definitions) if len(variants) == 1 else "JsonElement"
    kind = field.get("type")
    if isinstance(kind, list):
        kind = next((k for k in kind if k != "null"), None)
    if kind == "array":
        return "IReadOnlyList<" + wire_type(field.get("items"), definitions) + ">"
    if kind == "integer":
        return {"uint": "ulong", "uint64": "ulong", "uint32": "uint", "int64": "long",
                "int32": "int", "uint16": "ushort", None: "long"}[field.get("format")]
    return {"string": "string", "boolean": "bool", "number": "double"}.get(kind, "JsonElement")


def model(name, schema, definitions):
    fields = dict(schema.get("properties", {}))
    required = set(schema.get("required", []))
    alternatives = schema.get("oneOf", schema.get("anyOf", []))
    variants = {}
    for variant in alternatives:
        for key, field in variant["properties"].items():
            if key in fields and fields[key] != field and key != "type":
                raise ValueError(f"Conflicting variant field {name}.{key}")
            fields[key] = field
        if "type" in variant["properties"]:
            required.add("type")
            label, = variant["properties"]["type"]["enum"]
            variants[label] = [k for k in variant["required"] if k != "type"]
    if not alternatives and schema.get("type") != "object":
        raise ValueError(f"Unmapped payload {name}")
    result = [f"/// <summary>App Server <c>{name}</c> wire payload.</summary>",
              f"public sealed record {PREFIX}{name} : CodexAppServerPayload" +
              (", IJsonOnDeserialized, IJsonOnSerializing" if alternatives else ""), "{"]
    for field, desc in fields.items():
        prop = member(field)
        cs = wire_type(desc, definitions)
        needed = field in required
        allow_null = nullable(desc)
        if not needed or allow_null:
            cs += "?"
        result.append(f"    /// <summary>Wire field <c>{field}</c>.</summary>")
        result.append(f'    [JsonPropertyName("{field}")]')
        if needed and allow_null:
            result.append("    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]")
        modifier = "required " if needed else ""
        result.append(f"    public {modifier}{cs} {prop} {{ get; init; }}")
        result.append("")
    if alternatives:
        result.extend(["    void IJsonOnDeserialized.OnDeserialized() => Validate();",
                       "    void IJsonOnSerializing.OnSerializing() => Validate();", "",
                       "    private void Validate()", "    {"])
        if variants:
            result.extend(["        var valid = Type switch", "        {"])
            for label, keys in variants.items():
                rule = " && ".join(member(k) + " is not null" for k in keys) or "true"
                result.append(f'            "{label}" => {rule},')
            result.extend(['            null or "" => false,', "            _ => true,", "        };"])
        else:
            rules = [" && ".join(member(k) + " is not null" for k in v["required"]) for v in alternatives]
            result.append("        var valid = " + " || ".join("(" + rule + ")" for rule in rules) + ";")
        result.extend([f'        if (!valid) throw new JsonException("Missing {name} variant fields.");', "    }", ""])
    result.extend(["    /// <inheritdoc />", f'    public override string ToString() => "{PREFIX}{name} [redacted]";', "}"])
    return "\n".join(result)


def generate():
    version = json.loads((LIB / "AppServerProtocol.json").read_text())["version"]
    path = ROOT / "specs/codex-app-server" / version / "codex_app_server_protocol.schemas.json"
    definitions = json.loads(path.read_text())["definitions"]
    handwritten = set()
    for file in LIB.glob("*.cs"):
        if file == OUTPUT:
            continue
        text = file.read_text(encoding="utf-8-sig")
        if "CodexAppServerMethod<" in text or "CodexAppServerNotificationType<" in text:
            handwritten.update(re.findall(r'new\(\s*"([^"]+)"', text))
    records = {}
    sections = []
    for group, holder in (("ClientRequest", "Methods"), ("ServerNotification", "Notifications")):
        bindings = []
        for variant in definitions[group]["oneOf"]:
            row = variant["properties"]
            method, = row["method"]["enum"]
            if method in handwritten:
                continue
            field = row["params"]
            ref = field.get("anyOf", [field])[0].get("$ref")
            domain = definitions if ref and "/v2/" not in ref else definitions["v2"]
            param = ref.split("/")[-1] if ref else "NoParams"
            if ref:
                records[param] = domain[param]
            elif field != {"type": "null"}:
                raise ValueError(f"Unmapped request {method}")
            types = [param]
            if group == "ClientRequest":
                stem = param.removesuffix("Params") if ref else EMPTY[method]
                response = RESULTS.get(method, stem + "Response")
                if response != "ConfigWriteResponse":
                    records[response] = domain[response]
                types.append(response)
                descriptor = "CodexAppServerMethod"
            else:
                stem = param.removesuffix("Notification")
                descriptor = "CodexAppServerNotificationType"
            name = NAMES.get(method, stem)
            generic = ", ".join(PREFIX + t for t in types)
            metadata = ", ".join(("CodexAppServerJson" if t in ("ConfigWriteResponse", "NoParams")
                                  else "CodexAppServerContractsJson") + ".Default." + PREFIX + t for t in types)
            bindings.append(f'    /// <summary><c>{method}</c>.</summary>\n'
                            f'    public static {descriptor}<{generic}> {name} {{ get; }} =\n'
                            f'        new("{method}", {metadata});')
        sections.append("public static partial class CodexAppServer" + holder + "\n{\n" +
                        "\n\n".join(bindings) + "\n}")
    header = """// <auto-generated by scripts/generate-app-server-contracts.py />
#nullable enable
using System.Text.Json;
using System.Text.Json.Serialization;

namespace tryAGI.Codex;"""
    metadata = ["/// <summary>Source-generated metadata for schema-derived App Server contracts.</summary>",
                "[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,",
                "    NumberHandling = JsonNumberHandling.Strict)]"]
    metadata.extend(f"[JsonSerializable(typeof({PREFIX}{name}))]" for name in sorted(records))
    metadata.append("public partial class CodexAppServerContractsJson : JsonSerializerContext;")
    return "\n\n".join([header, *(model(k, v, definitions) for k, v in sorted(records.items())),
                        *sections, "\n".join(metadata)]) + "\n"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true")
    expected = generate()
    if parser.parse_args().check:
        if not OUTPUT.exists() or OUTPUT.read_text() != expected:
            raise SystemExit("Regenerate App Server contracts with scripts/generate-app-server-contracts.py")
    else:
        OUTPUT.write_text(expected, encoding="utf-8", newline="\n")
