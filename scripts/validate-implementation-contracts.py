#!/usr/bin/env python3
"""Bewaak de drift tussen de specificatie en de daadwerkelijke implementatie.

`validate-specification.py` valideert de specificatie zonder implementatiecode
aan te raken. Die grens blijft staan: dit is een afzonderlijke gate die precies
het omgekeerde doet en de gepubliceerde contracten vergelijkt met wat de runtime
werkelijk registreert.

Gecontroleerd wordt:

1. OpenAPI  <->  geregistreerde minimal-API-routes (publiek en intern).
2. Actioncatalog  <->  de live-write requirements in WriteReadinessService.
3. Datalaag  ->  geen volledige tabelloads die daarna lokaal worden geordend
   en begrensd, tenzij expliciet gereviewd.

De vergelijkingen zijn deterministisch: routes en requirements staan als
letterlijke strings of als `McopConstants`-constanten in de bron.
"""
from __future__ import annotations

from pathlib import Path
import re
import sys

try:
    import yaml
except ImportError as exc:  # pragma: no cover - identieke afhandeling als de spec-validator
    print(f"Missing validation dependency: {exc}. Install PyYAML.", file=sys.stderr)
    raise SystemExit(2)

ROOT = Path(__file__).resolve().parents[1]
ERRORS: list[str] = []
INFO: list[str] = []

HTTP_METHODS = ("get", "post", "put", "patch", "delete")

# Operaties die in het MVP-contract staan maar bewust nog niet zijn gebouwd.
# Deze lijst is een expliciete, gereviewde baseline: hij houdt de bestaande gaten
# zichtbaar en laat de gate falen zodra er een nieuw gat bij komt. Verwijder een
# regel zodra de endpoint is geïmplementeerd; voeg nooit een regel toe zonder
# dat de eigenaar het gat accepteert.
SPECIFIED_WITHOUT_IMPLEMENTATION = {
    # De worker haalt zijn providercredential nu via het executionGrant-pad; de
    # afzonderlijke sealed-envelope endpoint uit het interne contract bestaat niet.
    ("internal", "/jobs/{}/token-grants", "post"),
}


def normalize(path: str) -> str:
    """Maakt routeparameternamen en -constraints irrelevant voor de vergelijking."""
    return re.sub(r"\{[^}]*\}", "{}", path)


def read_text(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


def spec_operations(relative: str) -> set[tuple[str, str]]:
    document = yaml.safe_load(read_text(relative))
    return {
        (normalize(path), method)
        for path, item in (document.get("paths") or {}).items()
        for method in item
        if method in HTTP_METHODS
    }


def runtime_sources() -> list[str]:
    """Program.cs plus de endpointmodules waar de routegroep in wordt gevuld."""
    sources = [(ROOT / "apps" / "api" / "Program.cs").read_text(encoding="utf-8")]
    sources.extend(
        path.read_text(encoding="utf-8")
        for path in sorted((ROOT / "apps" / "api" / "Endpoints").glob("*.cs"))
    )
    return sources


def runtime_operations() -> tuple[set[tuple[str, str]], set[tuple[str, str]]]:
    public: set[tuple[str, str]] = set()
    internal: set[tuple[str, str]] = set()
    pattern = re.compile(
        r"\b(app|publicApi|internalApi)\.Map(Get|Post|Put|Patch|Delete)\(\s*\"([^\"]+)\"",
        re.S,
    )
    for source in runtime_sources():
        for group, method, path in pattern.findall(source):
            verb = method.lower()
            if group == "publicApi":
                public.add((normalize(path), verb))
            elif group == "internalApi":
                internal.add((normalize(path), verb))
            elif path.startswith("/api/v1"):
                public.add((normalize(path[len("/api/v1") :]) or "/", verb))
            elif path.startswith("/internal/v1"):
                internal.add((normalize(path[len("/internal/v1") :]) or "/", verb))
    return public, internal


def check_routes() -> None:
    documents = {
        "public": "openapi/mcop-mvp.openapi.yaml",
        "internal": "openapi/internal-worker-api-v1.yaml",
    }
    public_runtime, internal_runtime = runtime_operations()
    runtimes = {"public": public_runtime, "internal": internal_runtime}
    for surface, relative in documents.items():
        specified = spec_operations(relative)
        registered = runtimes[surface]
        for path, method in sorted(registered - specified):
            ERRORS.append(
                f"{surface}: {method.upper()} {path} is als route geregistreerd "
                f"maar ontbreekt in {relative}."
            )
        for path, method in sorted(specified - registered):
            if (surface, path, method) in SPECIFIED_WITHOUT_IMPLEMENTATION:
                INFO.append(
                    f"{surface}: {method.upper()} {path} staat in {relative} en is "
                    "geaccepteerd als nog niet geïmplementeerd."
                )
                continue
            ERRORS.append(
                f"{surface}: {method.upper()} {path} staat in {relative} maar is "
                "nergens in Program.cs of apps/api/Endpoints geregistreerd."
            )
        INFO.append(f"{surface}: {len(registered)} geregistreerde operations vergeleken met {relative}.")

    stale = {
        entry
        for entry in SPECIFIED_WITHOUT_IMPLEMENTATION
        if entry[1:] not in spec_operations(documents[entry[0]])
    }
    for surface, path, method in sorted(stale):
        ERRORS.append(
            f"{surface}: {method.upper()} {path} staat in SPECIFIED_WITHOUT_IMPLEMENTATION "
            "maar niet meer in de OpenAPI. Verwijder de regel uit de baseline."
        )


# Plaatsen waar een volledige set bewust in het geheugen wordt geordend en
# begrensd. Elke regel heeft een reden die niet met een pushdown op te lossen is.
# Voeg hier nooit iets aan toe zonder die reden expliciet te maken.
CLIENT_SIDE_PAGING_BASELINE = {
    # Ordent op een in C# berekende severityrang; niet vertaalbaar naar SQL.
    ("src/Mcop.Infrastructure/M8GovernanceService.cs", "ListAsync"),
    # Filtert eerst op een in-memory autorisatie-allowlist van profielcodes.
    ("src/Mcop.Infrastructure/ConfigurationRecoveryService.cs", "GetSnapshotAsync"),
    # De set is al server-side op honderd rijen begrensd.
    ("src/Mcop.Infrastructure/OperationsPlatformService.cs", "RepairAcceptedOccurrenceEvidenceAsync"),
}

METHOD_SIGNATURE = re.compile(
    r"^\s{4}(?:public|private|internal|protected)[^;{]*?\b(\w+)\s*(?:<[^>]*>)?\s*\("
)


def check_client_side_paging() -> None:
    """Vangt volledige tabelloads die daarna lokaal worden geordend en begrensd.

    Op PostgreSQL horen `ORDER BY` en `LIMIT` in de query. Twee keer eerder is
    hier de PostgreSQL-tak vergeten, waardoor productie de hele tabel las voor
    één pagina. Een methode die bewust op beide providers splitst bevat
    `IsSqlite()` en wordt overgeslagen.
    """
    found: set[tuple[str, str]] = set()
    for path in sorted((ROOT / "src").rglob("*.cs")):
        if {"obj", "bin", "Migrations"} & set(path.parts):
            continue
        lines = path.read_text(encoding="utf-8").splitlines()
        bounds = [
            (index, match.group(1))
            for index, line in enumerate(lines)
            if (match := METHOD_SIGNATURE.match(line))
        ]
        bounds.append((len(lines), ""))
        relative = path.relative_to(ROOT).as_posix()
        for position in range(len(bounds) - 1):
            start, name = bounds[position]
            body = lines[start : bounds[position + 1][0]]
            if "IsSqlite()" in "\n".join(body):
                continue
            for index, line in enumerate(body):
                if "ToListAsync" not in line:
                    continue
                window = "\n".join(body[index + 1 : index + 4])
                if re.search(r"\.OrderBy(Descending)?\(", window) and ".Take(" in window:
                    found.add((relative, name))

    for relative, name in sorted(found - CLIENT_SIDE_PAGING_BASELINE):
        ERRORS.append(
            f"{relative}: {name} laadt een volledige set en ordent en begrenst die "
            "daarna lokaal. Gebruik PortableQuery of een expliciete IsSqlite-splitsing."
        )
    for relative, name in sorted(CLIENT_SIDE_PAGING_BASELINE - found):
        ERRORS.append(
            f"{relative}: {name} staat in CLIENT_SIDE_PAGING_BASELINE maar past het "
            "patroon niet meer. Verwijder de regel uit de baseline."
        )
    INFO.append(
        f"Client-side paging: {len(found)} plaatsen gevonden, "
        f"{len(CLIENT_SIDE_PAGING_BASELINE)} gereviewd toegestaan."
    )


def domain_constants() -> dict[str, str]:
    constants: dict[str, str] = {}
    for path in (ROOT / "src" / "Mcop.Domain").glob("*.cs"):
        for match in re.finditer(
            r"public\s+const\s+string\s+(\w+)\s*=\s*\"([^\"]*)\"",
            path.read_text(encoding="utf-8"),
        ):
            constants[match.group(1)] = match.group(2)
    return constants


def resolve(token: str, constants: dict[str, str]) -> str | None:
    token = token.strip()
    if token.startswith('"') and token.endswith('"'):
        return token[1:-1]
    if token.startswith("McopConstants."):
        return constants.get(token[len("McopConstants.") :])
    return None


def live_write_requirements() -> dict[str, tuple[str, str]]:
    """Leest de action -> (provider, capability) tabel uit WriteReadinessService."""
    source = read_text("src/Mcop.Application/WriteReadinessService.cs")
    block = re.search(
        r"Requirements\s*=\s*new Dictionary<string, ActionRequirement>\((.*?)\n        \};",
        source,
        re.S,
    )
    if block is None:
        ERRORS.append(
            "WriteReadinessService: de Requirements-tabel kon niet worden gelezen; "
            "pas deze gate aan wanneer de vorm bewust wijzigt."
        )
        return {}

    constants = domain_constants()
    requirements: dict[str, tuple[str, str]] = {}
    for entry in re.finditer(
        r"\[([^\]]+)\]\s*=\s*new\(([^,]+),\s*([^)]+)\)",
        block.group(1),
    ):
        action = resolve(entry.group(1), constants)
        provider = resolve(entry.group(2), constants)
        capability = resolve(entry.group(3), constants)
        if action is None or provider is None or capability is None:
            ERRORS.append(
                f"WriteReadinessService: regel {entry.group(0).strip()} verwijst naar een "
                "constante die niet in Mcop.Domain is gevonden."
            )
            continue
        requirements[action] = (provider, capability)
    return requirements


def check_live_write_requirements() -> None:
    catalog = yaml.safe_load(read_text("catalogs/actions-mvp.v1.yaml"))
    actions = {
        item["code"]: item
        for item in (catalog.get("actions") or [])
        if isinstance(item, dict) and "code" in item
    }
    requirements = live_write_requirements()
    if not requirements:
        return

    for action_code, (provider, capability) in sorted(requirements.items()):
        action = actions.get(action_code)
        if action is None:
            ERRORS.append(
                f"WriteReadinessService: actie {action_code} staat in de live-write "
                "requirements maar niet in catalogs/actions-mvp.v1.yaml."
            )
            continue
        if action.get("capability") != capability:
            ERRORS.append(
                f"WriteReadinessService: actie {action_code} eist capability "
                f"'{capability}' terwijl de catalog '{action.get('capability')}' voorschrijft."
            )
        catalog_provider = action.get("provider")
        if catalog_provider not in (provider, "dynamic"):
            ERRORS.append(
                f"WriteReadinessService: actie {action_code} is aan provider "
                f"'{provider}' gebonden terwijl de catalog '{catalog_provider}' voorschrijft."
            )

    INFO.append(
        f"WriteReadinessService: {len(requirements)} live-write requirements "
        f"gevalideerd tegen {len(actions)} catalogusacties."
    )


def main() -> int:
    check_routes()
    check_live_write_requirements()
    check_client_side_paging()
    for line in INFO:
        print(f"info: {line}")
    for line in ERRORS:
        print(f"error: {line}", file=sys.stderr)
    print(f"\n{len(ERRORS)} errors, {len(INFO)} informational results.")
    return 1 if ERRORS else 0


if __name__ == "__main__":
    raise SystemExit(main())
