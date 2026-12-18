# U1 classroom-component verification harness

This directory is **test-only**. It is not referenced by `StudyLife.Client.csproj`, is not under
`wwwroot`, and is never shipped in the Blazor WASM bundle. It exists so the real
`classroom-visual.js` and `studyos-final.css` can be driven in a browser with deterministic
boundaries before U6 mounts the components in the app shell.

## Run

```powershell
# from the U1 worktree root, using the repository's Node
node tools/ui-final-u1-preview/serve.cjs
# open http://127.0.0.1:54821/tools/ui-final-u1-preview/
```

Test scenarios use the handoff's official 10:20–11:05 timeline and real D7 `ClassroomClock`
outputs emitted by `ClassroomHarnessFixtureGenerator`; no production data or feedback storage is
involved. The visible toolbar is only for this harness. It is hidden with `?clean=1`.

Useful query parameters:

- `scenario=math-1020|before-long|preparation|lunch|after-school|no-class|unknown|expired|long-title`
- `mode=timeline` (automatic 10:49:56 → 10:50 end bell → 10:55 start bell → English)
- `theme=light|dark` (`system` follows the system setting)
- `view=timetable&expanded=1` (island states; the timetable page is supplied by group 2/U6)
- `clean=1` (no test toolbar)

## Rebuild fixtures

```powershell
$env:STUDYOS_U1_FIXTURE_DIR = (Resolve-Path tools/ui-final-u1-preview/fixtures).Path
dotnet test tests/StudyLife.Client.Tests/StudyLife.Client.Tests.csproj `
  --filter 'FullyQualifiedName~ClassroomHarnessFixtureGenerator'
```

## Browser acceptance

```powershell
node tools/ui-final-u1-preview/browser-check.cjs
```

The check needs `playwright-core` (installed in the repository's test tooling or available through
Node resolution) and system Edge/Chrome. Set `U1_EVIDENCE_DIR` to write evidence outside the
worktree.
