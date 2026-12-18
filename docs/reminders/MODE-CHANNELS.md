# StudyOS reminder modes and bundled audio

Android 5.3.8 / 5308 adds three local reminder modes while keeping the existing course
snapshot, dynamic timetable, exact alarms, notification copy and learning data unchanged.

## Behaviour

| Mode | Formal class start | Formal class end | Preparation / 5 min before end | Lunch end |
| --- | --- | --- | --- | --- |
| Home | full start bell | full end bell | soft prompt | soft prompt |
| Library | two short silent vibrations | one light silent vibration | visual notification only | two short silent vibrations |
| Silent | visual only | visual only | visual only | visual only |

“Today” ends at the next midnight in Asia/Shanghai. After that the effective mode falls back to
Home without rescheduling any course. Both the long-press sheet on the Today island and the
`/reminders` page read and write the same native preference through the restricted
`StudyOSReminderBridge` (protocol v1, `reminder-mode-set`).

Mode switches only write `SharedPreferences` (`studyos_reminder_modes`) and ensure channels.
They do not call `applyPlan`, do not touch AlarmManager, and do not post a notification.
Each alarm resolves the current mode at delivery time, so an already scheduled reminder uses
the newly selected mode immediately, including after process death or reboot.

## Notification channels

Seven fixed channel ids are created once and never overwritten:

- `studyos_mode_home_start_v3`, `studyos_mode_home_end_v3`, `studyos_mode_home_soft_v3`
- `studyos_mode_library_double_v1` (`[0,45,120,45]` ms), `studyos_mode_library_single_v1`
  (`[0,35]` ms), `studyos_mode_library_quiet_v1`
- `studyos_mode_silent_visual_v1`

Library and silent channels explicitly use a null sound. If Android reports that a non-home
channel has acquired a sound (or unwanted vibration) through a system customization, the app
resolves a fresh silent guard channel instead of ever falling back to an audible one. Existing
legacy v1/v2 channels are never created, modified, renamed or deleted by this generation; their
settings and older audio resources remain packaged only for that legacy compatibility.

Only `VIBRATE` (normal install-time permission) was added. There is no location permission, no
global volume change, no Do Not Disturb bypass and no network requirement for audio.

## Bundled default audio

Selected from three genuine Freesound CC0 recordings; no audio was composed, synthesized or
generated. See [MODE-AUDIO-NOTICES.md](MODE-AUDIO-NOTICES.md) for source pages, authors and
licence evidence. The APK packages Group C (soft folk guitar, Freesound 246315):

- `res/raw/studyos_mode_home_start.wav` — 5.00 s
- `res/raw/studyos_mode_home_end.wav` — 4.70 s
- `res/raw/studyos_mode_home_soft.wav` — 1.50 s

All three are PCM 16-bit mono 44.1 kHz. Candidate sets A/B/C with the same trims as MP3 are
provided in the accompanying audio-candidate handoff delivery (not stored in this repository).

## Verification

- Android JVM: 81 tests (`ReminderModePolicyTest`, bridge validation, existing suites).
- Android emulator: `ReminderModesInstrumentedTest` 3/3 exercises real channel storage,
  persistence/switch-no-re-registration, and real AlarmManager → receiver → NotificationManager
  delivery for all three modes, plus regression suites.
- JS: 61 tests (including 6 long-press detector tests and strict bridge validation).
- Client: 1186 tests, including 5 new mode UI/parsing tests.
- Full .NET solution: 4773 tests passing (Shared 584, Tts 24, Client 1186, Server 2979).

Emulator tests establish channel, scheduling and UI behaviour. They do not establish human
listening quality or the physical feel of vibration on the phone.
