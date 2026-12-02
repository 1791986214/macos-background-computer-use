# Windows WGC live-window acceptance

Run from the interactive Windows desktop with Node 22. For the packaged
distribution, `wbcu.exe` and `wbcuf.exe` are at the package root and the
Win32 fixture and verifier are under `testapps`.

```text
node .\testapps\wgc-live-verify.mjs
node .\testapps\wgc-live-verify.mjs --bench
```

To use the verifier from the repository, pass the candidate package root.

```text
node tests\fixtures\win\wgc-live-verify.mjs C:\candidate
```

The verifier launches its own non-activating animated window, synthetic
occluder and current-user Worker. It checks exact HWND/PID binding, actual
fixture colors matched to observed window title sequences, three progressing
WGC frames before and three during confirmed occlusion, and one unchanged
WGC generation. The second window appears above the target briefly. The
verifier does not send keyboard or pointer input. It removes its synthetic
PNGs and cleans up its own session and processes.

Exit 0 requires the visible and occluded checks plus cleanup. Nonzero means
the proof failed or was incomplete. `--bench` adds 100 requests per layer for
reused/reconnecting ping and reused WGC metadata via `wbcuf bench`.

## Reproduce the PC004 stage3 window-style comparison

Stage3 returned `CreateForWindow` HRESULT `0x80070057` for the animation
target through both the private Worker and direct CLI. The standard Win32
GUI target passed actual WGC pixel validation. Both target variants were
unowned top-level windows created with `WS_OVERLAPPEDWINDOW` at
`(120,120)`, with requested outer size `720×560`. The animation target
used `WS_EX_NOACTIVATE` and a different paint path. Microsoft specifies
that `CreateForWindow` takes a window HWND and returns an HRESULT. Its API
reference does not publish a window-style eligibility matrix.
[CreateForWindow reference](https://learn.microsoft.com/windows/win32/api/windows.graphics.capture.interop/nf-windows-graphics-capture-interop-igraphicscaptureiteminterop-createforwindow)

The updated animation target uses the standard extended style in the
default mode. Both modes use `SW_SHOWNOACTIVATE` and
`SWP_NOACTIVATE` during show. The independent occluder is a topmost
nonactivating tool window and is never the capture target. The report
includes actual style bits, HWND root and owner, bounds, show-time
activation, and method and HRESULT diagnostics.
[ShowWindow](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-showwindow)
[SetWindowPos](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-setwindowpos)
[Extended window styles](https://learn.microsoft.com/windows/win32/winmsg/extended-window-styles)

In a copy of the stage3 package, replace only
`testapps/wbcu-testapp-win32.dll` and `testapps/wgc-live-verify.mjs`.
Keep the stage3 engine and fast client for both runs. Choose new report
filenames. The verifier saves JSON directly as UTF-8.

```text
node .\testapps\wgc-live-verify.mjs --report .\wgc-standard-style.json
node .\testapps\wgc-live-verify.mjs --legacy-target-style --report .\wgc-legacy-style.json
```

The second run changes only the animation target's `WS_EX_NOACTIVATE`
bit. A differing outcome is evidence about the tested Windows build and
target. Both runs require fresh live WGC and matching target pixels to pass.

For the frame-clock follow-up, keep the same stage4 fixture and fast client
and replace only `wbcu.dll` and the verifier. Use new output files for a
standard and legacy rerun. A live frame now reports the raw compositor
value and native QPC sample, QPC frequency, the two signed age differences
in 100 ns units, and the basis selected for that stream. Rejected stamps
produce timing diagnostics and do not publish a new live frame. The test
recomputes the reported frame age from these values when present and
checks that compositor timestamps advance in the same basis.
[WGC compositor timestamp](https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.direct3d11captureframe.systemrelativetime)
[Native QPC clock](https://learn.microsoft.com/en-us/windows/win32/sysinfo/acquiring-high-resolution-time-stamps)
