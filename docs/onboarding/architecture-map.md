# Daybreak — Architecture Map

> Step 2 of the onboarding workflow. Companion to [`repo-scan-report.html`](./repo-scan-report.html).
> Scope: 9-project .NET 10 solution, ~990 files. Custom launcher for Guild Wars that injects an ASP.NET Core DLL into the live game process and exposes the game state over localhost REST.

---

## 1. Module dependency graph

```mermaid
graph TD
    subgraph Platform["Platform shells (x64, .NET 10-windows)"]
        WIN[Daybreak.Windows<br/>26 files · WebView2 + MSAL]
        LIN[Daybreak.Linux<br/>28 files · Photino + Wine]
    end

    CORE[Daybreak.Core<br/>431 files · Blazor UI + 38 service domains]
    SHARED[Daybreak.Shared<br/>295 files · contracts + DTOs<br/><br/>⚠ leaks Photino.Blazor + AspNetCore.Components]

    subgraph Injection["Injection pair (x86, NativeAOT)"]
        INJ[Daybreak.Injector<br/>7 files · spawns + injects]
        API[Daybreak.API<br/>71 files · injected Kestrel server]
    end

    GEN[Daybreak.Generators<br/>6 files · Roslyn IIncrementalGenerator]
    INST[Daybreak.Installer<br/>2 files · download/extract/update]
    TEST[Daybreak.Tests<br/>13 files · 2.0% coverage]

    GWCA[(Dependencies/GWCA<br/>79 .h headers + gwca.dll x86)]

    WIN --> CORE
    LIN --> CORE
    CORE --> SHARED
    CORE -.spawns.-> INJ
    INJ -.injects.-> API
    API --> SHARED
    API -.[Analyzer].-> GEN
    GEN -.reads.-> GWCA
    API -.P/Invoke.-> GWCA
    INST --> SHARED
    TEST --> CORE
    TEST --> SHARED

    classDef leaked fill:#3d2418,stroke:#d29922,stroke-width:2px,color:#fff
    classDef vendored fill:#2a1f3d,stroke:#8957e5,stroke-width:2px,color:#fff
    class SHARED leaked
    class GWCA vendored
```

**Edges to remember:**

- The `Daybreak.Generators` reference from `Daybreak.API.csproj` uses `OutputItemType="Analyzer" ReferenceOutputAssembly="false"` — the generator runs at compile time, never ships at runtime.
- The vendored **`gwca.dll` (x86 PE32)** is consumed by `Daybreak.API` two ways: (a) at compile time, `Daybreak.Generators` reads its PE export table to emit `[LibraryImport]` bindings; (b) at runtime, the same DLL is `<None Include>`'d into output and loaded by P/Invoke from inside the injected process.
- `Daybreak.Core` does not depend on `Daybreak.API` or `Daybreak.Injector` at the project level. It launches `Daybreak.Injector.exe` as a subprocess and talks to `Daybreak.API` over HTTP — process boundaries, not assembly references.

---

## 2. Entry points

| Project | Entry | What it does |
|---|---|---|
| `Daybreak.Windows` | [Daybreak.Windows/Launcher.cs:14](../../Daybreak.Windows/Launcher.cs) — `[STAThread] static void Main` | Calls inherited `Launch.Launcher.SetupBootstrap()` then `LaunchSequence(WindowsPlatformConfiguration)` |
| `Daybreak.Linux` | [Daybreak.Linux/Launcher.cs:7](../../Daybreak.Linux/Launcher.cs) — `static void Main` | Same shape with `LinuxPlatformConfiguration` |
| `Daybreak.Injector` | [Daybreak.Injector/Program.cs:176](../../Daybreak.Injector/Program.cs) — top-level statements | CLI router for modes `winapi` / `stub` / `launch` / `resume` |
| `Daybreak.Installer` | [Daybreak.Installer/Program.cs:352](../../Daybreak.Installer/Program.cs) — top-level statements | Waits for Daybreak/GW to exit, then `PerformFreshInstall()` (GitHub releases) or `PerformUpdate()` (local zip) |
| `Daybreak.API` | [Daybreak.API/EntryPoint.cs:33](../../Daybreak.API/EntryPoint.cs) — `[UnmanagedCallersOnly(EntryPoint = "ThreadInit")]` | DLL entry called by the injector after load. Finds port (5080+), builds Kestrel app, returns port |
| `Daybreak.Core` | [Daybreak.Core/Launch/Launcher.Bootstrap.cs:16](../../Daybreak.Core/Launch/Launcher.Bootstrap.cs) — `SetupBootstrap()` | Composition root. Sets up logging, options manager, plugin service (loaded *first* so plugins can contribute services) |
| `Daybreak.Shared` | — | No entry point. Contracts + DTOs only. |
| `Daybreak.Tests` | MSTest discovery | 12 `.cs` test files, mostly model unit tests. No injection/API/UI coverage. |
| `Daybreak.Generators` | [Daybreak.Generators/GenerateGWCABindings.cs:27](../../Daybreak.Generators/GenerateGWCABindings.cs) — `[Generator(LanguageNames.CSharp)] : IIncrementalGenerator` | Emits `Daybreak.API/Interop/GWCA.cs` at compile time |

### Cross-platform abstraction boundary

It's a clean shell-shell-core split. `Daybreak.Windows.Launcher` and `Daybreak.Linux.Launcher` each contain ~10 lines of `Main` and inherit everything from `Daybreak.Core.Launch.Launcher`. Platform divergence lives in two `*PlatformConfiguration` classes that get passed into `LaunchSequence()`. This is well-factored — refactors here are safe.

---

## 3. Boundaries — what's clean, what's leaked

### Daybreak.Shared (intent: contracts + DTOs, framework-free)

**Clean part:** ~38 service interface folders mirroring `Daybreak.Core/Services/`, all the model classes under `Models/Guildwars/`, validators, exception types, extensions for primitive types.

**Leakage to flag (HIGH):**
- [`Daybreak.Shared.csproj:25`](../../Daybreak.Shared/Daybreak.Shared.csproj) references **`Photino.Blazor`** — a desktop UI framework. A "shared" project should not depend on the UI host.
- [`Daybreak.Shared/Extensions/JSRuntimeExtensions.cs:1`](../../Daybreak.Shared/Extensions/JSRuntimeExtensions.cs) imports `Microsoft.AspNetCore.Components` — web/UI framework leakage.
- [`Daybreak.Shared/Services/Privilege/IPrivilegeManager.cs`](../../Daybreak.Shared/Services/Privilege/IPrivilegeManager.cs) accepts `ComponentBase` parameters — couples the abstraction to Blazor.

These three are the first refactor candidates if you want `Daybreak.Shared` to be portable / testable without a UI runtime.

### Daybreak.Core (intent: cross-platform launcher logic + Blazor UI)

`Services/` has 38 sub-domains (Api, ApplicationLauncher, BuildTemplates, DXVK, DirectSong, Mods, Plugins, ReShade, Updater, …). `Views/` holds the Blazor pages. The `Launch/` directory is the composition root. `wwwroot/` ships static assets.

The pattern is rigorously "interface in `Daybreak.Shared/Services/X/`, implementation in `Daybreak.Core/Services/X/`" — useful uniformity, but the surface is wide enough that adding a service touches two projects. Worth a short "house style" note in CLAUDE.md.

---

## 4. Happy-path data flow — Launch GW from button click to API attached

```mermaid
sequenceDiagram
    autonumber
    actor User
    participant UI as LaunchView<br/>(Blazor)
    participant Core as ApplicationLauncher<br/>(Daybreak.Core)
    participant Bridge as DaybreakInjector<br/>(Daybreak.Windows)
    participant Inj as Daybreak.Injector.exe<br/>(x86 NativeAOT)
    participant GW as Guild Wars process
    participant API as Daybreak.API.dll<br/>(injected Kestrel)
    participant Scan as ApiScanningService<br/>(Daybreak.Core, background)

    User->>UI: click Launch
    UI->>UI: LaunchSelectedConfiguration()
    UI->>Core: LaunchGuildwars(config, mods)
    Core->>Bridge: Launch(executable, args)
    Bridge->>Inj: spawn with mode "launch"
    Inj->>GW: CreateProcess(suspended) + multiclient patch
    Inj-->>Bridge: stdout: ProcessId, ThreadHandle
    Bridge-->>Core: (processId, threadHandle)
    Core->>Bridge: Resume(threadHandle)
    Bridge->>Inj: spawn with mode "resume"
    Inj->>GW: ResumeThread → game runs
    Note over GW,API: DLL injection happens here<br/>(see Gap A)
    GW->>API: call ThreadInit
    API->>API: FindAvailablePort(5080+)
    API->>API: CreateApplication(port) + Kestrel
    Scan->>API: GET http://localhost:{5080..5100}/api/v1/rest/health
    API-->>Scan: 200 OK
    Scan->>Scan: discoveredApis[processId] = http://localhost:port
    UI->>Core: AttachDaybreakApiContext(launchedContext)
    Core-->>UI: apiContext (poll up to 10s)
    UI->>UI: render FocusView
```

### Step-by-step references

| # | File:line | Snippet |
|---|---|---|
| Click | [Daybreak.Core/Views/LaunchView.razor:12](../../Daybreak.Core/Views/LaunchView.razor) | `<button @onclick="this.ViewModel.LaunchSelectedConfiguration">` |
| Route | [LaunchView.razor.cs:110](../../Daybreak.Core/Views/LaunchView.razor.cs) | `LaunchSelectedConfiguration() → LaunchGuildWars(...)` |
| Launch decision | [LaunchView.razor.cs:369](../../Daybreak.Core/Views/LaunchView.razor.cs) | `if (appContext is not null) AttachContext(...) else LaunchContext(...)` |
| Service entry | [ApplicationLauncher.cs:59](../../Daybreak.Core/Services/ApplicationLauncher/ApplicationLauncher.cs) | `LaunchGuildwars(...) → LaunchGuildwarsProcess(...)` |
| Injector call | [ApplicationLauncher.cs:331](../../Daybreak.Core/Services/ApplicationLauncher/ApplicationLauncher.cs) | `daybreakInjector.Launch(executable, ..., args, ct)` |
| Subprocess bridge | [Daybreak.Windows/Services/Injection/DaybreakInjector.cs:71](../../Daybreak.Windows/Services/Injection/DaybreakInjector.cs) | spawns `Daybreak.Injector.exe ["launch", elevated, exePath, args]`; parses stdout for ProcessId/ThreadHandle |
| Suspended launch | [Daybreak.Injector/ProcessLauncher.cs:11](../../Daybreak.Injector/ProcessLauncher.cs) | `LaunchClient(...)` with `CreationFlags.CreateSuspended`, then `McPatch(handle)` for multiclient |
| Resume | [Daybreak.Injector/Program.cs:234](../../Daybreak.Injector/Program.cs) | `ThreadResumer.Resume(threadHwnd)` |
| DLL bootstrap | [Daybreak.API/EntryPoint.cs:28](../../Daybreak.API/EntryPoint.cs) | `[UnmanagedCallersOnly(EntryPoint="ThreadInit")] ThreadInit → FindAvailablePort → CreateApplication → StartServer` |
| Kestrel up | [Daybreak.API/EntryPoint.cs:132](../../Daybreak.API/EntryPoint.cs) | `await app.RunAsync()` |
| Discovery | [Daybreak.Core/Services/Api/ApiScanningService.cs:16](../../Daybreak.Core/Services/Api/ApiScanningService.cs) | scans ports 5080–5100 every 10s, probes `/api/v1/rest/health` |
| UI attach | [LaunchView.razor.cs:663](../../Daybreak.Core/Views/LaunchView.razor.cs) | polls `AttachDaybreakApiContext` up to ~10s |

### Resolved findings (was: documented gaps)

- **Gap A (RESOLVED) — DLL injection happens between launch-suspended and resume, called by services not the launcher.** After `ApplicationLauncher` spawns GW suspended, `mod.OnGuildWarsCreated(...)` fires (around [`ApplicationLauncher.cs:386`](../../Daybreak.Core/Services/ApplicationLauncher/ApplicationLauncher.cs)). Four services react and inject DLLs into the suspended process before resume:
  - [`DaybreakApiService.cs:216`](../../Daybreak.Core/Services/Api/DaybreakApiService.cs) — calls `stubInjector.Inject(context.Process, dllName, "EntryPoint", ct)` for `Daybreak.API.dll` (uses **stub** mode — see Gap B).
  - [`UModService.cs:177`](../../Daybreak.Core/Services/UMod/UModService.cs) — `processInjector.Inject(process, "uMod.dll", ...)` (uses **winapi** mode).
  - [`ReShadeService.cs:170`](../../Daybreak.Core/Services/ReShade/ReShadeService.cs) — injects `dxgi.dll` via winapi.
  - [`ToolboxService.cs:366`](../../Daybreak.Core/Services/Toolbox/ToolboxService.cs) — injects toolbox DLLs on demand via winapi.
  After all `OnGuildWarsCreated` hooks run, the launcher calls `daybreakInjector.Resume(threadHandle)` and the game starts. The two injector modes differ deliberately: **`winapi`** (`ProcessInjector.cs`) does the textbook `VirtualAllocEx` + `WriteProcessMemory` + `CreateRemoteThread(LoadLibraryW)` and is used for passive DLLs (uMod, ReShade); **`stub`** (`StubInjector.cs`) writes a hand-assembled x86 shellcode that calls `LoadLibraryA` then `GetProcAddress("EntryPoint")` then invokes the entry point directly, capturing its `int` return value as the remote thread's exit code. Stub mode is necessary for Daybreak.API because the launcher needs the port number back.

- **Gap B (RESOLVED) — The port is returned via the stub's remote-thread exit code, not via polling.** `Daybreak.API/EntryPoint.cs ThreadInit` returns the chosen port; `StubInjector` runs `ThreadInit` as the stub, waits with `WaitForSingleObject`, and reads `GetExitCodeThread` ([`StubInjector.cs:122`](../../Daybreak.Injector/StubInjector.cs)) → returns it as the `Inject` result. [`DaybreakApiService.cs:226`](../../Daybreak.Core/Services/Api/DaybreakApiService.cs) consumes it directly: `var port = result;`. The poll-based `ApiScanningService` (scans `5080..5100` every 10s) is the **fallback path** for attaching to GW processes that are already running when Daybreak starts — not the primary launch path. Two valid paths: (1) Daybreak launches GW → port arrives via stub exit code; (2) Daybreak finds GW already running → discovers via port scan.

---

## 5. REST + WebSocket surface (Daybreak.API)

**Host config:** Kestrel on dynamic port 5080+ ([EntryPoint.cs:24](../../Daybreak.API/EntryPoint.cs)). NativeAOT, no IIS, `OutOfProcess` hosting model. CORS allows `localhost`, `guildwars.app`, `gwmarket.net`. WebSocket keep-alive 30s. **No authentication** — relies on the localhost-only injection threat model. **OpenAPI** at `/openapi`, **Scalar UI** at `/scalar`.

### REST endpoints (14 total across 5 controllers)

| Route | Verb | Returns |
|---|---|---|
| `/api/v1/rest/login` | GET | `LoginInfo` |
| `/api/v1/rest/character-select` | GET | `CharacterSelectInformation` |
| `/api/v1/rest/character-select/{identifier}` | POST | switch character (UUID or name) |
| `/api/v1/rest/main-player/state` | GET | `MainPlayerState` (HP, energy, position, currency, level) |
| `/api/v1/rest/main-player/quest-log` | GET | `QuestLogInformation` |
| `/api/v1/rest/main-player/info` | GET | `MainPlayerInformation` (name, account, PvP rating) |
| `/api/v1/rest/main-player/build` | GET | `BuildEntry` (primary/secondary, attrs, skills) |
| `/api/v1/rest/main-player/build?code=...` | POST | load build by template code |
| `/api/v1/rest/main-player/instance-info` | GET | `InstanceInfo` (map, district, foes killed/to-kill, difficulty) |
| `/api/v1/rest/main-player/title` | GET | `TitleInfo` (active title tier, rank points) |
| `/api/v1/rest/main-player/build-context` | GET | unlocked professions + skills |
| `/api/v1/rest/inventory` | GET | `InventoryInformation` |
| `/api/v1/rest/party/loadout` | GET | `PartyLoadout` |
| `/api/v1/rest/party/loadout` | POST | update party comp + henchmen/hero builds |
| `/api/v1/rest/health` | GET | implied — used by `ApiScanningService` for discovery (find the route handler in `Health/`) |

Largest controller: `MainPlayerController` (114 lines, 9 endpoints). **No god-classes.**

### WebSocket surface — scaffolded but not wired

[`Daybreak.API/WebSockets/UpdateWebSocketRoute.cs`](../../Daybreak.API/WebSockets/UpdateWebSocketRoute.cs) defines an abstract base for binary-message updates with ArrayPool buffering. But:

- `WebApplicationBuilderExtensions.WithWebSocketRoutes()` and `WebApplicationExtensions.UseWebSocketRoutes()` are **no-op stubs**.
- No concrete `UpdateWebSocketRoute` subclass is registered.
- Several controller XML doc comments mention "websocket endpoint" as the recommended source for state updates, but none exists.

This is a **known unfinished area** — likely intentional infrastructure for future push-based state, currently unused. Refactor candidate: either wire it up or remove it before someone wastes a day looking for the missing endpoint.

---

## 6. GWCA interop pipeline

```mermaid
flowchart LR
    subgraph Compile["Compile time (Daybreak.Generators)"]
        DLL[gwca.dll<br/>x86 PE32]
        HDR[GWCA/Include/**.h<br/>79 headers]
        PE[PeExportReader.cs<br/>walks PE export table]
        DEM[MsvcDemangler.cs<br/>?Func@NS@@... → Func]
        CPP[CppHeaderParser.cs<br/>regex-based AST]
        GEN[GenerateGWCABindings.cs<br/>IIncrementalGenerator]

        DLL --> PE
        HDR --> CPP
        PE --> GEN
        DEM --> GEN
        CPP --> GEN
    end

    subgraph Emit["Emit"]
        GWCSCS[Daybreak.API/Interop/GWCA.cs<br/>~2700 lines, AUTO-GENERATED<br/>nested partial classes per C++ namespace<br/>each method [LibraryImport(EntryPoint=mangled)]]
    end

    subgraph Runtime["Runtime (inside GW process)"]
        HAND[Hand-written:<br/>Frame.cs, FixedArrays.cs, GWHwnd.cs,<br/>HookEntry.cs, MemoryPackExtensions.cs,<br/>UnmanagedStruct.cs, ManagedFrame.cs]
        SVCS[Services/Interop/<br/>GameContextService, AgentContextService,<br/>SkillbarContextService, InstanceContextService]
        DLLR[gwca.dll<br/>loaded via P/Invoke]
    end

    GEN --> GWCSCS
    GWCSCS -.calls.-> DLLR
    HAND --> SVCS
    GWCSCS --> SVCS
```

### Confirmed: `Daybreak.API/Interop/GWCA.cs` IS auto-generated

- File starts with `// <auto-generated>` header.
- Declares `partial class GWCA` so the generator can extend it.
- Lines 23–296 are diagnostic comments emitted by the generator (struct counts, skip reasons).
- Lines 302+ are nested `public static partial class` per C++ namespace, each with `[LibraryImport(DllName, EntryPoint = "?Func@NS@@…")]` declarations.
- Example: `[LibraryImport(DllName, EntryPoint = "?CreateCommand@Chat@GW@@…")] public static partial void CreateCommand(HookEntry* h, ushort* p, nint cb);` ([GWCA.cs:656](../../Daybreak.API/Interop/GWCA.cs))

**This file is not for human editing.** Treat it as build output. To change a binding, regenerate by editing the generator or the headers.

### Companions (hand-written — *do* edit these)

| File | Role |
|---|---|
| [Frame.cs](../../Daybreak.API/Interop/Frame.cs) | `[StructLayout(Explicit, Size = 0x1AC)]` with `[FieldOffset(...)]` mirroring GW's UI frame struct. Magic numbers throughout. |
| [FixedArrays.cs](../../Daybreak.API/Interop/FixedArrays.cs) | `[GenerateFixedArray(Size = 0x14)]` etc. — declarative fixed-size buffer types. |
| [HookEntry.cs](../../Daybreak.API/Interop/HookEntry.cs) | `[GWCAEquivalent("HookEntry")]` marker struct, opaque MinHook handle. The `[GWCAEquivalent]` attribute is how the generator learns which C# types to substitute for C++ ones. |
| [GWHwnd.cs](../../Daybreak.API/Interop/GWHwnd.cs), [ManagedFrame.cs](../../Daybreak.API/Interop/ManagedFrame.cs), [MemoryPackExtensions.cs](../../Daybreak.API/Interop/MemoryPackExtensions.cs), [UnmanagedStruct.cs](../../Daybreak.API/Interop/UnmanagedStruct.cs) | Marshalling helpers and serialization adapters. |
| [GuildWars/GuildWarsArray.cs](../../Daybreak.API/Interop/GuildWars/GuildWarsArray.cs) | `struct GuildWarsArray<T> where T:unmanaged` — generic wrapper for GW's `Array` template, implements `IEnumerable<T>`. `[GWCAEquivalent("Array")]`. |
| [GuildWars/WrappedPointer.cs](../../Daybreak.API/Interop/GuildWars/WrappedPointer.cs) | Type-safe pointer wrapper. |

### How regeneration works

1. `Daybreak.API.csproj` declares `gwca.dll` as `<AdditionalFiles>`.
2. `Daybreak.API.csproj` references `Daybreak.Generators` as `OutputItemType="Analyzer"`.
3. At build time, the generator:
   - Reads PE exports from `gwca.dll` (`PeExportReader`).
   - Demangles each export with `MsvcDemangler` → `(NamespaceParts[], FunctionName, ParameterTypes[], ReturnType)`.
   - Parses headers in `Dependencies/GWCA/Include/GWCA/{Constants,Context,GameContainers,GameEntities,Managers,Packets,Utilities}/*.h` (`CppHeaderParser`).
   - Builds a type map from `[GWCAEquivalent]` attributes on hand-written types ([GenerateGWCABindings.cs:93](../../Daybreak.Generators/GenerateGWCABindings.cs)).
   - Emits the nested `partial class` tree into `Daybreak.API/Interop/GWCA.cs` plus enums/structs into `Daybreak.API.Interop.GuildWars` namespace.
4. Roslyn compiles the emitted source alongside the rest of `Daybreak.API`.

**Key fragility:** `gwca.dll` and `Dependencies/GWCA/Include/**.h` must come from the same upstream GWCA commit, and that commit must match the live game build. There is no version assertion linking the binary to the headers — a mismatch will compile fine and crash inside GW.

---

## 7. Anti-patterns and risks (flag-only)

### HIGH

- **Shared layer leaks UI/web frameworks** — `Daybreak.Shared.csproj` references `Photino.Blazor`; `JSRuntimeExtensions.cs` imports `Microsoft.AspNetCore.Components`; `IPrivilegeManager` takes `ComponentBase`. Makes `Daybreak.Shared` un-host-able and un-testable in isolation.
- **PluginsService loads unsandboxed** — [`Daybreak.Core/Services/Plugins/PluginsService.cs:139`](../../Daybreak.Core/Services/Plugins/PluginsService.cs) does `Activator.CreateInstance(entryPoint)` with no AppDomain isolation, no signature check, and load failures are caught and ignored (lines 148–151). Plugins run with full launcher privileges (filesystem, network, GW memory access). **Untested.**
- **Empty catches mask config + network errors** — [`SecretManager.cs:30`](../../Daybreak.Core/Configuration/SecretManager.cs) returns empty JSON on any exception loading secrets. [`ApiScanningService.cs:165`](../../Daybreak.Core/Services/Api/ApiScanningService.cs) returns `(port, null)` on any deserialization failure. Both swallow without logging.
- **DLL injection has magic constants and no validation** — [`Daybreak.Injector/ProcessInjector.cs:34–49`](../../Daybreak.Injector/ProcessInjector.cs) uses raw `0x3000` (`MEM_COMMIT|MEM_RESERVE`), `0x4` (`PAGE_READWRITE`), `0x102` (`WAIT_TIMEOUT`), `0xFFFFFFFF` (`WAIT_FAILED`) without named constants. No checksum/signature on the DLL being injected. No cleanup on partial failure (orphan thread, leaked memory). **Untested.**
- **Test coverage is 2.0% on a process-injection product** — `Daybreak.Tests` only covers model classes (Item, Quest, Rune, Material) and two services. The injection pipeline, REST API, plugin loader, updater, and UI bindings have zero automated coverage.

### MEDIUM

- **`BuildTemplateManager` is wide** — [`Daybreak.Shared/Services/BuildTemplates/BuildTemplateManager.cs`](../../Daybreak.Shared/Services/BuildTemplates/BuildTemplateManager.cs) has ~22 public methods spanning Base64 codec, JSON serialization, file I/O, and format detection. Split into Encoder + Parser + Repository.
- **`Frame.cs` has hardcoded GW memory layout** — `Size = 0x1AC`, `[FieldOffset(0x0008..0x018C)]`, bit-flag checks `(FrameState & 0x4)`, `& 0x200`, `& 0x10` — no field names explain what these are. Refactor: link each offset to a comment in the originating GW reverse-engineered header.
- **REST controllers call `Daybreak.API/Interop/` directly via service layer** — [`MainPlayerService.cs`](../../Daybreak.API/Services/Interop/MainPlayerService.cs) (~528 lines) marshals game memory through `GameContextService`/`AgentContextService`/`SkillbarContextService`. Any GW client update can break HTTP endpoints. Worth a thin facade that the controllers depend on instead.
- **WebSocket framework is scaffolded but unused** — see §5. Either wire or remove.
- **Updater untested** — [`ApplicationUpdater.cs:22–90`](../../Daybreak.Core/Services/Updater/ApplicationUpdater.cs) downloads GitHub releases, extracts ZIPs, marks registry. Errors logged but extraction not validated. Corrupted download leaves no rollback.
- **Hand-rolled C++ tooling in `Daybreak.Generators`** — `CppHeaderParser` (regex-based AST), `MsvcDemangler` (~498 lines of MSVC name mangling), `PeExportReader` (PE32 walker without external libs). Works but is bespoke. Worth inline comments documenting the supported syntax + known limits, and a comparison note vs. `libclang` / Tree-sitter.

### LOW

- **`OperationCanceledException` swallowed silently** — [`ApiScanningService.cs:116`](../../Daybreak.Core/Services/Api/ApiScanningService.cs) catches and ignores. Cancellation is expected, but a debug-level log helps diagnosis.
- **Dead files in `Dependencies/GWCA/`** — `UIMessages.h.bak`, `GWCAVersion.h.in`. Safe one-commit deletion.
- **`Daybreak.Installer` is two files** — needs a one-line purpose note in CLAUDE.md so it isn't deleted as vestigial.

---

## 8. Where to look first (quick-reference)

| Question | Start here |
|---|---|
| "How does the launcher start?" | [Daybreak.Core/Launch/Launcher.Bootstrap.cs](../../Daybreak.Core/Launch/Launcher.Bootstrap.cs) |
| "What runs when the user clicks Launch?" | [Daybreak.Core/Views/LaunchView.razor.cs:110](../../Daybreak.Core/Views/LaunchView.razor.cs) |
| "How does GW get injected?" | [Daybreak.Injector/ProcessInjector.cs](../../Daybreak.Injector/ProcessInjector.cs) (note: gap in the launch trace — see §4) |
| "What does the API expose?" | [Daybreak.API/Controllers/](../../Daybreak.API/Controllers/) + `/openapi` once running |
| "How are GWCA bindings made?" | [Daybreak.Generators/GenerateGWCABindings.cs](../../Daybreak.Generators/GenerateGWCABindings.cs) — never edit `Daybreak.API/Interop/GWCA.cs` |
| "How are plugins loaded?" | [Daybreak.Core/Services/Plugins/PluginsService.cs](../../Daybreak.Core/Services/Plugins/PluginsService.cs) + [Examples/Plugins/SimplePlugin/](../../Examples/Plugins/SimplePlugin/) |
| "Where does config live?" | `appsettings.json` files embedded as resources; `Daybreak.Core/Configuration/` for the manager |
| "How does the updater work?" | [Daybreak.Core/Services/Updater/ApplicationUpdater.cs](../../Daybreak.Core/Services/Updater/ApplicationUpdater.cs) + [Daybreak.Installer/Program.cs](../../Daybreak.Installer/Program.cs) |
