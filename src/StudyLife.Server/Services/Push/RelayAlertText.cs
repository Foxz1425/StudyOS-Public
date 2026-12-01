// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;

namespace StudyLife.Server.Services.Push;

/// <summary>
/// Makes the text of an alert fit the relay's encrypted content (relay.v1, section 9). The product
/// rule comes first and is the same as on the direct Apple way (<see cref="PushAlertText"/>, counted
/// in UTF-16 code units). The contract counts something else: the BYTES of the compact JSON
/// plaintext, UTF-8 after escaping, at most 2560 with the envelope id and the JSON syntax included.
/// Ordinary text stays far below that (600 code units are at most 1800 bytes); only text full of
/// control characters, which the plaintext writes as six-byte <c>\u00XX</c> escapes, can exceed it.
/// This class guarantees the limit for every input, so the client library never has to refuse.
/// Pure functions, no I/O.
/// </summary>
internal static class RelayAlertText
{
    /// <summary>relay.v1, section 9: the padded plaintext is at most 10 blocks of 256 bytes.</summary>
    internal const int MaxPlaintextBytes = 2560;

    /// <summary>Length of an envelope id: base64url of 16 bytes.</summary>
    private const int EnvelopeIdChars = 22;

    /// <summary>The plaintext around the two texts: <c>{"body":"","id":"","title":""}</c> plus the id.</summary>
    internal static readonly int FrameBytes = "{\"body\":\"\",\"id\":\"\",\"title\":\"\"}".Length + EnvelopeIdChars;

    /// <summary>What title and body may use together, counted as <see cref="EncodedLength"/>.</summary>
    internal static readonly int MaxTextBytes = MaxPlaintextBytes - FrameBytes;

    private const string Ellipsis = "…";
    private const int EllipsisBytes = 3;

    /// <summary>Title and body as they are encrypted: well-formed Unicode, cut by the product
    /// rule, and together within <see cref="MaxTextBytes"/>. A text that has to be shortened for
    /// the byte limit is cut between two text elements (never inside a UTF-8 sequence, a
    /// surrogate pair or a combining sequence) and ends with an ellipsis; the body gives way
    /// first, the title only if it could not fit on its own.</summary>
    public static (string Title, string Body) Fit(PushAlert alert)
    {
        var title = PushAlertText.Truncate(WellFormed(alert.Title), PushAlertText.MaxTitleLength);
        var body = PushAlertText.Truncate(WellFormed(alert.Body), PushAlertText.MaxBodyLength);

        if (EncodedLength(title) > MaxTextBytes) title = CutToBytes(title, MaxTextBytes);
        var left = MaxTextBytes - EncodedLength(title);
        if (EncodedLength(body) > left) body = CutToBytes(body, left);
        return (title, body);
    }

    /// <summary>The bytes <paramref name="text"/> takes inside the plaintext's JSON string: UTF-8
    /// with the minimal escapes the contract prescribes (quote, backslash, control characters).</summary>
    internal static int EncodedLength(string text)
    {
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes()) bytes += EncodedLength(rune);
        return bytes;
    }

    private static int EncodedLength(Rune rune) => rune.Value switch
    {
        '"' or '\\' or '\b' or '\f' or '\n' or '\r' or '\t' => 2,
        < 0x20 => 6,
        _ => rune.Utf8SequenceLength,
    };

    /// <summary>An unpaired surrogate is not text and cannot be encoded as UTF-8: it becomes
    /// U+FFFD, as every lenient encoder would write it.</summary>
    private static string WellFormed(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }
            return Repair(text);
        }
        return text;
    }

    private static string Repair(string text)
    {
        var repaired = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes()) repaired.Append(rune.ToString());
        return repaired.ToString();
    }

    private static string CutToBytes(string text, int maxBytes)
    {
        if (maxBytes < EllipsisBytes) return "";
        var kept = new StringBuilder();
        var used = EllipsisBytes;
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            var cost = EncodedLength(element);
            if (used + cost > maxBytes) break;
            kept.Append(element);
            used += cost;
        }
        return kept.Append(Ellipsis).ToString();
    }
}
