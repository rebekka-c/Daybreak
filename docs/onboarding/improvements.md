# Daybreak — Improvement Backlog

A concrete, prioritized list of refactor opportunities surfaced during the onboarding pass.
Each item has a **size** (S/M/L), a **risk addressed**, and a **first-step pointer**.

Companion to [`architecture-map.md`](./architecture-map.md) (analysis) and [`CLAUDE.md`](../../CLAUDE.md) (project memory).

> Sizes are very rough: **S** = a focused PR, half-day or less. **M** = a few days of focused work. **L** = a meaningful refactor, usually with design discussion needed first.

---

## Quick wins (do these first)

### Q1. Delete the dead WebSocket scaffolding · S
Remove [`Daybreak.API/WebSockets/UpdateWebSocketRoute.cs`](../../Daybreak.API/WebSockets/UpdateWebSocketRoute.cs), [`WebApplicationBuilderExtensions.cs`](../../Daybreak.API/WebSockets/WebApplicationBuilderExtensions.cs), [`WebApplicationExtensions.cs`](../../Daybreak.API/WebSockets/WebApplicationExtensions.cs).
Confirmed: zero concrete subclasses, both extension methods are no-op stubs, no client-side code in Core. Added in commit `f08104a` and never wired. Several controller XML doc comments reference a websocket endpoint that doesn't exist — those mentions need cleanup too.
**Risk addressed:** false signal in the API surface; future engineer wastes a day looking for the missing endpoint.

### Q2. Remove the two stale files in the vendored tree · S
- [`Dependencies/GWCA/Include/GWCA/Constants/UIMessages.h.bak`](../../Dependencies/GWCA/Include/GWCA/Constants/UIMessages.h.bak) — stray backup.
- [`Dependencies/GWCA/Include/GWCA/GWCAVersion.h.in`](../../Dependencies/GWCA/Include/GWCA/GWCAVersion.h.in) — CMake template, meaningless when GWCA is consumed pre-built (the generated `.h` is what matters).

### Q3. Replace magic constants in the injector with named flags · S
[`Daybreak.Injector/ProcessInjector.cs:34–49`](../../Daybreak.Injector/ProcessInjector.cs) uses raw `0x3000` (MEM_COMMIT|MEM_RESERVE), `0x4` (PAGE_READWRITE), `0x102` (WAIT_TIMEOUT), `0xFFFFFFFF` (WAIT_FAILED). [`StubInjector.cs:163`](../../Daybreak.Injector/StubInjector.cs) already defines named `AllocationType` constants — extract to a shared `Daybreak.Injector/NativeMethods.cs` and reuse.
**Risk addressed:** unreadable security-critical code; copy-paste bugs.

### Q4. Add a `// where to rebuild gwca.dll` note to README · S
The biggest *operational* risk in the repo. Vendored `gwca.dll` (335 KB, x86 PE32, v4.1.1) is consumed at compile time (PE export reading) and runtime (P/Invoke), with no documented rebuild process. A header refresh that forgets the binary will compile fine and crash inside GW.
First step: add a section to README explaining which upstream commit, build flags, and toolchain produced the current `gwca.dll`, then capture as [ADR-0001](#adr-template) (see template below).
**Risk addressed:** binary/header version drift; bus factor.

### Q5. Replace empty catches with logged catches · S
- [`SecretManager.cs:30`](../../Daybreak.Core/Configuration/SecretManager.cs) — bare `catch {}` returns empty JSON on any secret-loading exception.
- [`ApiScanningService.cs:165`](../../Daybreak.Core/Services/Api/ApiScanningService.cs) — bare `catch {}` returns `(port, null)` on any deserialization failure.
- [`ApiScanningService.cs:116`](../../Daybreak.Core/Services/Api/ApiScanningService.cs) — `OperationCanceledException` swallowed (acceptable, but should log Debug-level).
At minimum, log Warning-level with the exception. Cancellations log Debug.
**Risk addressed:** silent failures during config or network issues.

---

## High-priority structural fixes

### H1. Plug the `Daybreak.Shared` framework leakage · M
`Daybreak.Shared` should hold contracts + DTOs only. Three concrete leaks:
- [`Daybreak.Shared.csproj:25`](../../Daybreak.Shared/Daybreak.Shared.csproj) references `Photino.Blazor`.
- [`Daybreak.Shared/Extensions/JSRuntimeExtensions.cs`](../../Daybreak.Shared/Extensions/JSRuntimeExtensions.cs) imports `Microsoft.AspNetCore.Components`.
- [`Daybreak.Shared/Services/Privilege/IPrivilegeManager.cs`](../../Daybreak.Shared/Services/Privilege/IPrivilegeManager.cs) accepts `ComponentBase` parameters.

**Approach:** move the leaky helpers into `Daybreak.Core` (where they belong), redefine `IPrivilegeManager` to take an opaque `IPrivilegeContext` interface, and remove the `Photino.Blazor` reference from Shared.
**Risk addressed:** can't unit-test Shared in isolation; can't reuse Shared in non-UI contexts (e.g., a CLI tool, a future server-side companion).

### H2. Introduce an `IGameStateProvider` facade between controllers and Interop · M
All five REST controllers reach through a service straight to unsafe pointer dereference (`gameContext.Pointer->World`, `gameContext.Pointer->Character->PlayerName`, `gameContext.Pointer->Items->Inventory`). Confirmed uniform across [`LoginController`](../../Daybreak.API/Controllers/Rest/LoginController.cs), [`CharacterSelectController`](../../Daybreak.API/Controllers/Rest/CharacterSelectController.cs), [`MainPlayerController`](../../Daybreak.API/Controllers/Rest/MainPlayerController.cs), [`InventoryController`](../../Daybreak.API/Controllers/Rest/InventoryController.cs), [`PartyController`](../../Daybreak.API/Controllers/Rest/PartyController.cs).

**Approach:** define `IGameStateProvider` exposing safe, semantic methods (`GetCurrentPlayerName()`, `TryGetWorldState(out WorldState)`, etc.). Implementations live in `Services/Interop/` and own all `unsafe` blocks. Controllers depend only on `IGameStateProvider`. Lets you mock the API for tests, decouples the REST surface from GW's memory layout, and concentrates `unsafe` to one auditable file.
**Risk addressed:** REST contracts change every time a GW client update reshapes a struct; tests would require running game.

### H3. Add `AssemblyLoadContext` isolation around plugin loads · L
[`PluginsService.cs:139`](../../Daybreak.Core/Services/Plugins/PluginsService.cs) loads plugins via `Activator.CreateInstance(entryPoint)` into the launcher's default ALC. Plugins get full `IServiceProvider` access, can override host services, can read credentials, can reach into the injection pipeline.

**Approach:** load each plugin into a per-plugin `AssemblyLoadContext` (collectible). Wrap registered services with `DispatchProxy` so plugins only register *their own* types — block re-registration of host-owned types. Plumsy is just discovery + manifest validation; isolation has to be added on top.
**Risk addressed:** malicious or buggy plugin can compromise launcher state, exfiltrate credentials, or destabilize the API.

### H4. Add plugin signature / hash verification · M
No allow-list, signature check, or content hashing today. [`PluginsService`](../../Daybreak.Core/Services/Plugins/PluginsService.cs) trusts whatever DLL is at the configured path. A writable `Daybreak.options` JSON is enough to point at an arbitrary DLL.

**Approach:** maintain a manifest (`Daybreak.Core/Services/Plugins/PluginManifest.json`) mapping plugin names → expected SHA-256 hash + optional Authenticode publisher. Check hash before `Activator.CreateInstance`. This is a useful interim step before doing the full ALC isolation in H3.
**Risk addressed:** path-injection attack; tampered plugin DLL.

### H5. Build out `Daybreak.Tests` from 2.0% toward useful coverage · L
12 test files vs. 588 production .cs. The existing tests cover models (Item, Quest, Rune, Material) and two helper services. Zero coverage on injection, API, plugin, updater, UI bindings.

**Suggested first targets** (in priority order):
1. **`Daybreak.API/Services/`** — round-trip tests for each REST controller using `WebApplicationFactory<Program>`, mocking `IGameStateProvider` (which means H2 first).
2. **`Daybreak.Generators`** — golden-file test for `GenerateGWCABindings` against a frozen mini-DLL + headers fixture, so a generator regression is loud.
3. **`Daybreak.Core/Services/Plugins/PluginsService`** — unit-test discovery, validation, load-failure handling. Use a tiny test plugin in `Daybreak.Tests/Fixtures/`.
4. **`Daybreak.Core/Services/Updater/ApplicationUpdater`** — integration test against a fake GitHub Releases response, verify rollback on extraction failure.
5. **`Daybreak.Core/Services/Api/ApiScanningService`** — unit-test the port-scan loop with an in-memory HTTP client.

**Risk addressed:** refactoring a launcher that injects into a live game with no safety net is high-risk.

---

## Medium-priority refactors

### M1. Split `BuildTemplateManager` · M
[`Daybreak.Shared/Services/BuildTemplates/BuildTemplateManager.cs`](../../Daybreak.Shared/Services/BuildTemplates/BuildTemplateManager.cs) — ~22 public methods spanning Base64 codec, JSON serialization, file I/O, and format detection.
Split into `BuildTemplateEncoder` (codec only), `BuildTemplateRepository` (in-memory cache + file I/O), `BuildTemplateManager` (orchestrator).

### M2. Stage plugin loading after host startup · M
TODO comment at [`PluginsService.cs:20`](../../Daybreak.Core/Services/Plugins/PluginsService.cs) flags this. Currently plugins load *during* bootstrap, which means a broken plugin can corrupt host initialization with no recovery path.
Move plugin activation into an `IHostedService` that runs after `IApplicationStarted`.

### M3. Validate stub-injector return value before treating it as a port · S/M
[`DaybreakApiService.cs:226`](../../Daybreak.Core/Services/Api/DaybreakApiService.cs) does `var port = result; if (port <= 0) ...`. A malformed stub or a partial DLL load could return a non-port integer that's `> 0`. Sanity-check that `result` is in the expected range (`5080 ≤ port ≤ 65535`) and add a health check before declaring the API attached.

### M4. Document the magic offsets in `Daybreak.API/Interop/Frame.cs` · S
[`Frame.cs`](../../Daybreak.API/Interop/Frame.cs) — `Size = 0x1AC`, `[FieldOffset(0x0008)]…[FieldOffset(0x018C)]`, bit-flag checks `(FrameState & 0x4)`, `& 0x200`, `& 0x10`. Hex offsets are unavoidable but each one needs a comment linking to the GW reverse-engineered struct it mirrors (or to the GWCA header that documents it).

### M5. Per-plugin scoped options storage · S
[`PluginsService`](../../Daybreak.Core/Services/Plugins/PluginsService.cs) stores all plugin options in the global `Daybreak.options` JSON. Move to `Plugins/<PluginName>/options.json` so a misbehaving plugin can't collide with another's keys.

### M6. Consolidate the 38 mirrored `Services/<X>` folders into a documented house style · S
Both `Daybreak.Core/Services/` and `Daybreak.Shared/Services/` have ~38 sub-domains. The split is consistent — interface in Shared, impl in Core — but the surface is wide. Either:
(a) accept it and document the convention prominently in CLAUDE.md (already done) + add a project template / source generator that scaffolds a new domain in both projects, or
(b) collapse data-only domains into Shared alone (no impl in Core means no Core folder).

### M7. Add a thin abstraction over `Daybreak.Generators`' bespoke C++ tooling · M
`CppHeaderParser.cs` (regex-based AST), `MsvcDemangler.cs` (~498 lines), `PeExportReader.cs` (PE32 walker) all hand-rolled. They work, but each is a single point of failure when GWCA upstream changes shape.
**Approach:** at least add comprehensive header comments documenting supported syntax + known limits, and a unit-test harness with frozen input → expected output. Consider a longer-term migration to `libclang` bindings if the parser starts breaking on header refreshes.

---

## Low-priority polish

### L1. Add a one-line purpose note to `Daybreak.Installer.csproj` · S
Two-file project. Either add a README in the project folder or a `<Description>` element in the csproj so it isn't deleted by mistake.

### L2. Replace MEGA cloud client with a documented choice · S
[`MegaApiClient`](https://www.nuget.org/packages/MegaApiClient/) is in the dep list — likely for plugin/mod distribution. Document why MEGA over GitHub Releases or S3. If it's load-bearing for a feature, capture as ADR.

### L3. Cancellation-token discipline pass · M
Many service methods accept `CancellationToken` but a spot-check shows some don't propagate to async children. Worth a focused pass with [Microsoft.VisualStudio.Threading.Analyzers](https://www.nuget.org/packages/Microsoft.VisualStudio.Threading.Analyzers/) once enabled.

### L4. Centralize `appsettings` embedding · S
Each NativeAOT project re-declares `<EmbeddedResource Include="Configuration\appsettings.*.json" />`. Move to `Directory.Build.props` so new AOT projects get it for free.

---

## Suggested ADRs to capture

These are decisions worth writing down because they aren't obvious from the code:

1. **ADR-0001 — gwca.dll provenance.** Where it's built from, with what toolchain, by whom, and how to refresh it without breaking the headers. Critical for bus factor.
2. **ADR-0002 — Why two injection modes (winapi vs stub).** Document that `winapi` is for passive DLLs and `stub` is for DLLs whose entry point returns a value (the API port). Without this, a future contributor will collapse the modes.
3. **ADR-0003 — Why `Daybreak.API/Interop/GWCA.cs` is auto-generated.** Document the generator pipeline (PE export read → MSVC demangle → header parse → emit), the `[GWCAEquivalent]` attribute contract, and the rule "never edit `GWCA.cs` directly."
4. **ADR-0004 — Why the launcher polls for the API port instead of using the stub return value as the only mechanism.** Document that the poll is the *attach to existing* path, not the *launch* path.
5. **ADR-0005 — Plugin trust model.** Once a plugin trust model is chosen (signature? manifest? hash list?), capture as ADR. Currently there is none — that's also a recordable decision.

When you're ready, [`docs/adr/`](../adr/) (TBD — create when first ADR is written) is the conventional location.

---

## ADR template

Suggested skeleton, kept short:

```markdown
# ADR-NNNN — <decision title>

**Status:** Proposed | Accepted | Superseded by ADR-XXXX
**Date:** YYYY-MM-DD
**Authors:** <handle>

## Context
What is the situation that requires a decision? What constraints, what's been tried?

## Decision
What did we decide? Be specific — exact files, exact API shapes.

## Consequences
What gets easier? What gets harder? What's now off-limits?

## References
- file:line refs
- Related issues / PRs
- Prior art
```
