# Daybreak onboarding

Lay-of-the-land artifacts for getting up to speed on the Daybreak codebase before refactoring. Generated 2026-05-03 from a fresh structural pass over the repo.

For project overview, build requirements, and Win/Linux setup, see the top-level [`README.md`](../../README.md).
For project conventions and refactor gotchas, see [`CLAUDE.md`](../../CLAUDE.md).

## Artifacts in this folder

| File | What it is |
|---|---|
| [`repo-scan-report.html`](./repo-scan-report.html) | Interactive asset audit. Per-project verdicts (Core Asset / Extract / Rebuild / Deprecate), vendored library inventory, GWCA version, dead-weight callouts, file-extension breakdown, structural risks. Open in a browser. |
| [`architecture-map.md`](./architecture-map.md) | Full architecture analysis. Module dependency graph (Mermaid), 14-step launch-and-inject sequence diagram (Mermaid), entry points for all 9 projects, REST + WebSocket inventory, GWCA interop pipeline, prioritized anti-patterns. |
| [`improvements.md`](./improvements.md) | Prioritized refactor backlog: 5 quick wins, 5 high-priority structural fixes, 7 medium refactors, 4 low-priority polish items. Each with size (S/M/L), risk addressed, and a first-step file:line pointer. |

Also: [`docs/adr/`](../adr/) — three Architectural Decision Records capturing decisions a new contributor would otherwise have to rediscover: gwca.dll provenance, the two injection modes, and the auto-generated `GWCA.cs` rule.

## Where to start

**If you have 5 minutes:** read [`CLAUDE.md`](../../CLAUDE.md) — it's the distillation.

**If you have 20 minutes:**

1. [`README.md`](../../README.md) — what the project is + how to build it
2. [`architecture-map.md`](./architecture-map.md), §§ 1–4 — the module graph and the launch-and-inject trace
3. [`architecture-map.md`](./architecture-map.md), § 7 — the anti-pattern list (so you know what's intentional vs. accidental before you "fix" something)

**If you're about to refactor a specific area:**

| You're touching… | Read first |
|---|---|
| Anything in `Daybreak.API/Interop/` | architecture-map § 6 — confirm the file is hand-written before editing (auto-generated `GWCA.cs` ≠ hand-written `Frame.cs`) |
| The launch flow | architecture-map § 4 — note the documented Gap A (DLL injection mechanism) and Gap B (no port IPC) |
| The plugin system | architecture-map § 7 (HIGH) — unsandboxed, untested |
| A REST endpoint | architecture-map § 5 — full inventory + auth/CORS rules |
| `Daybreak.Shared` | architecture-map § 3 + repo-scan structural risks — Photino/AspNetCore leakage |
| The updater | repo-scan structural risks — untested, no rollback on partial failure |

## What's in the repo, in one paragraph

Daybreak is a .NET 10 cross-platform launcher for Guild Wars. The Windows and Linux shells are ~10-line `Main` methods that defer to `Daybreak.Core` (composition root + Blazor UI + 38 service domains). When the user clicks Launch, Core spawns `Daybreak.Injector.exe` (x86 NativeAOT) which creates GW.exe suspended, patches it for multiclient, and resumes it. A second injection step (the gap noted in architecture-map § 4) loads `Daybreak.API.dll` into GW's address space; that DLL is also x86 NativeAOT and runs an ASP.NET Core Kestrel server on the first free port from 5080. The launcher discovers the API by polling `/api/v1/rest/health` on `5080..5100` every 10 seconds. Game memory access goes through GWCA — a vendored x86 C++ DLL whose bindings are auto-generated at compile time by `Daybreak.Generators` from the DLL's PE export table plus 79 C++ headers. The plugin system loads third-party DLLs unsandboxed via Plumsy. Test coverage is 2.0%.

## How these artifacts were generated

Three skills run in sequence:

1. **`repo-scan`** — file classification, vendored library detection, per-module verdicts → `repo-scan-report.html`
2. **`codebase-analyzer`** — entry points, module boundaries, data flow trace, API surface, interop pipeline, anti-patterns → `architecture-map.md`
3. **`codebase-onboarding`** — distillation into a keeper `CLAUDE.md` + this index

If the codebase changes meaningfully, regenerate by running the same three skills again.
