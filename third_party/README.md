# Vendored MPL-2.0 Dependencies

Both libraries below are licensed under MPL-2.0 (see each directory's `LICENSE` file and source headers) and vendored here so their SMBus mutex handling can be patched at the source.

## BlackSharp.Core 1.2.5
- Upstream: https://github.com/Blacktempel/BlackSharp
- Commit: `01cfd57117fd0e63ed6cefcfd74d8a82b730ebbb`
- License: MPL-2.0 (`third_party/BlackSharp.Core/LICENSE`)
- Patches:
  - `BlackSharp.Core.csproj`: disabled package/XML doc generation, pinned `<Version>1.2.5</Version>`, added `InternalsVisibleTo` for `LibreHardwareMonitorLib.Tests`.
  - `Interop/Windows/Mutexes/WorldMutex.cs`: treat `WAIT_ABANDONED` (`0x80`) as acquired alongside `WAIT_OBJECT_0` (`0`) in `Lock(uint)` so `WorldMutexGuard.Dispose()` always releases the mutex instead of leaking ownership.

## RAMSPDToolkit-NDD 1.6.4
- Upstream: https://github.com/Blacktempel/RAMSPDToolkit
- Commit: `198556be922df8aa870b0c37fd6e8b23cd02d0fd`
- License: MPL-2.0 (`third_party/RAMSPDToolkit/LICENSE`)
- Built with `RELEASE_NDD`; embedded driver blobs (`Resources/`) and the BSD-licensed WinRing0 `Windows/Driver/Implementations/WinRing0/OLS*.cs` files (compiled out under `RELEASE_NDD`) are omitted.
- Patches:
  - `RAMSPDToolkit.csproj`: references vendored `BlackSharp.Core.csproj` via `ProjectReference`, sets `AssemblyName=RAMSPDToolkit-NDD` and `RELEASE_NDD`, adds `InternalsVisibleTo` for `LibreHardwareMonitorLib.Tests`.
  - `LibreHardwareMonitorLib.csproj`: replaced NuGet `RAMSPDToolkit-NDD 1.6.1` with `ProjectReference` to this project and bumped `System.Management` from `10.0.12` to `10.0.13` to match `RAMSPDToolkit` 1.6.4.
  - `I2CSMBus/SMBusPawnIO.cs` (`I2CSMBusXfer`, `SMBusDetect`), `I2CSMBus/SMBusPiix4.cs`, `I2CSMBus/SMBusI801.cs`, `I2CSMBus/SMBusNCT6775.cs`, `I2CSMBus/SMBusSkylakeIMC.cs`, `I2CSMBus/WindowsSMBusDetector.cs`: check `WorldMutexGuard.IsLockAcquired` and return `-EBUSY` / `false` / `continue` without touching hardware on timeout.
  - `I2CSMBus/SMBusPiix4.cs`: replaced em-dashes in register comments with ASCII hyphens.
