// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

namespace StudyLife.Client.Components.Forms;

/// <summary>What <see cref="FormField"/> hands to its control so the label, hint and error are
/// wired to it: the id the label points at, the ids of the hint and error, and the invalid state.</summary>
public sealed record FormFieldContext(string Id, string? DescribedBy, bool Invalid)
{
    /// <summary>Splat onto the control: <c>@attributes="field.Attributes"</c>. aria-describedby and
    /// aria-invalid are only present when they apply.</summary>
    public IReadOnlyDictionary<string, object> Attributes
    {
        get
        {
            var attributes = new Dictionary<string, object> { ["id"] = Id };
            if (DescribedBy is not null) attributes["aria-describedby"] = DescribedBy;
            if (Invalid) attributes["aria-invalid"] = "true";
            return attributes;
        }
    }
}
