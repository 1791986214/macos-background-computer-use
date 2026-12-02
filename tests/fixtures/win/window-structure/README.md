# Windows window structure probe

Windows .NET 8 only. Extract the complete published directory on the
interactive PC, then supply the already-identified handle and its exact PID.

```text
dotnet .\wbcu-window-structure.dll --pid 1234 --hwnd 0x10204
```

Optional limits are `--max-nodes 200` and `--timeout-ms 2200` per probe.
Publish with the repo's .NET 8 SDK:

```text
dotnet publish tests/fixtures/win/window-structure/WindowStructure.csproj -c Release -o out/window-structure -p:UseAppHost=false
```

The five independent bounded probes report UIA Raw, Control and Content
counts and histograms, LegacyIAccessible pattern availability, MSAA
`OBJID_CLIENT` role and direct child count, and native child HWND class
families, parent-child process counts and target window DPI. Reports use
`observed`, `partial`, `unsupported`, `timeout`, `target_mismatch` and
`error` statuses. The top-level `complete` flag requires a full observed
result for each probe. `ok` can also cover bounded, explicit partial or
unsupported results. Unverified/error/timeout returns nonzero.

The tool reads structural metadata from the selected HWND subtree only.
It does not read window titles, accessible names, values, or screenshots,
or send input. Unknown framework IDs and classes are aggregated without
emitting their raw strings. A Chromium-compatible window class does not
identify Electron or establish support for another window. Record login
and chat windows as separate observations.
