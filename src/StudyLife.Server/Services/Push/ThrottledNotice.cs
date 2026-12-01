// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Server.Services.Push;

/// <summary>
/// Counts occurrences of one kind of event and lets the caller write a log line about them at
/// most once per <paramref name="interval"/>: the first occurrence is reported at once, later
/// ones are counted and reported together with the next line that is due. An operator sees that
/// (and how often) something happens without one line per push. Thread-safe.
/// </summary>
internal sealed class ThrottledNotice(TimeProvider time, TimeSpan interval)
{
    private readonly Lock _gate = new();
    private long _pending;
    private long _lastReported;
    private bool _reportedBefore;

    /// <summary>Records one occurrence. True when a line is due now; <paramref name="count"/> is
    /// then the number of occurrences since the last line, this one included.</summary>
    public bool Record(out long count)
    {
        lock (_gate)
        {
            _pending++;
            if (_reportedBefore && time.GetElapsedTime(_lastReported) < interval)
            {
                count = 0;
                return false;
            }
            count = _pending;
            _pending = 0;
            _lastReported = time.GetTimestamp();
            _reportedBefore = true;
            return true;
        }
    }
}
