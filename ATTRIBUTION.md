# Attribution and licensing

## Upstream copyright

StudyAtrium (formerly StudyLife) is copyright **© 2026 Lukas Körber** and is licensed under
**AGPL-3.0-only**.

- Source: <https://github.com/lukislp/studylife>
- AI add-on: <https://github.com/lukislp/studylife-ai>
- The upstream licence text is kept unchanged in [`LICENSE`](LICENSE).
- Per-file SPDX headers of upstream files are retained; generated or data files are covered by
  [`REUSE.toml`](REUSE.toml) where present.

## Statement of derivation

**StudyOS is a derivative personal fork of StudyAtrium, not an original work.** It was forked at
upstream commit `2f9823a8` (tag `v4.10.0`) and extended for one learner's exam preparation.
The original product, architecture, API, authentication, calendar, focus timer, notes, statistics,
planner, PWA and most of the source code are StudyAtrium's work. StudyOS is not affiliated with,
sponsored by or endorsed by Lukas Körber.

## StudyOS-specific areas (current)

- `src/StudyLife.Server/Gaokao/`: six-subject exam plan and profile, effective teacher/policy source,
  mastery and exam records, resource bindings, auto rolling schedule, AI coach/scheduling core.
- `src/StudyLife.Server/Gaokao/CoreOnly/`: classroom-clock snapshot, D5 unified feedback ledger and
  legacy fallback, D7 device authorization and reminder/evidence services.
- `src/StudyLife.Client/Components/Classroom`, `UiFinal`, `Reminders`, `Records` and the shell on
  `MainLayout`: finalized paper-white/cinnabar and warm-black/gold theme, single classroom clock and
  island, mobile Today/Timetable/Records entries, unified feedback and reminder settings.
- `src/StudyLife.Shared/CoreOnly`, `src/StudyLife.Client/wwwroot/js/classroom`, `reminder-sync.js`:
  D2/D5 pure clock/feedback logic, visual geometry and motion policy, reminder sync bridge.
- `android/StudyOS-TWA` and `android/core-only-d4`: Java WebView shell, native theme/splash/error and
  app-info pages, reminders, notification channels, device authorization/background refresh, and
  pure-Java sync/bridge core. These are StudyOS additions, not upstream source.
- Simplified Chinese as a first-class language with upstream contribution PR #704 (merged via
  upstream squash `5090558`); the local branch history is not published here.
- Bundled UI fonts: Inter and Noto Sans/Serif CJK subsets under SIL Open Font License 1.1; see
  `src/StudyLife.Client/wwwroot/fonts/studyos-final/NOTICE.md` and `LICENSES/OFL-1.1.txt`.

## Third-party components

The authoritative generated list is [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md). It lists
third-party .NET packages and non-NuGet components. The Android module uses standard Gradle wrapper
artifacts and resolves AndroidX dependencies from Gradle repositories rather than vendoring their
source; their licence terms apply on redistribution. The generated OpenAPI document is derived from
the server controllers in this repository.

## Network use

AGPL-3.0-only includes a network-use source offer. Running a modified version as a network service
requires offering its corresponding source to users of that service; redistributing the software
requires complying with the AGPL. This is a summary, not legal advice; [`LICENSE`](LICENSE) is binding.
