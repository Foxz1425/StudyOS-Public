// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using System.Runtime.CompilerServices;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using I18nTextService = Toolbelt.Blazor.I18nText.I18nText;

namespace StudyLife.Client.Tests;

/// <summary>
/// Shared bUnit infrastructure that makes component tests independent of scheduling.
///
/// A component that loads its texts (<c>await I18nText.GetTextTableAsync(this)</c>) renders once with
/// empty texts and re-renders when the table arrives on a thread-pool thread. A re-render replaces the
/// event handler ids, and bUnit silently drops an event sent for an id that no longer exists, so a test
/// that did Find(...).Click() between the two renders lost its event, depending only on timing (a loaded
/// CI runner, parallel test classes). The fix is to make the load finish BEFORE the first render:
/// <see cref="PreloadI18nText"/> loads every text table of the client up front, after which each
/// component's GetTextTableAsync returns an already completed task and its first render is its final one.
/// </summary>
internal static class BunitTestSupport
{
    /// <summary>bUnit waits only 1 s by default (WaitForState, WaitForAssertion, WaitForElement), which a
    /// parallel run on a busy machine can exceed while a thread-pool thread is starved. A wait that
    /// succeeds returns at once, so the longer limit only costs time when something is really broken.</summary>
    internal static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [ModuleInitializer]
    internal static void RaiseDefaultWaitTimeout() => BunitContext.DefaultWaitTimeout = WaitTimeout;

    private static readonly Type[] TextTableTypes = typeof(StudyLife.Client.Shared.ModalDialog).Assembly
        .GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: false, Namespace: "StudyLife.Client.I18nText" }
                    && t.GetConstructor(Type.EmptyTypes) is not null)
        .ToArray();

    private static readonly MethodInfo GetTextTable =
        typeof(I18nTextService).GetMethod(nameof(I18nTextService.GetTextTableAsync))!;

    private sealed class TextTableLoader : ComponentBase;

    /// <summary>Loads all text tables into the context's I18nText service and waits for it. Does nothing when
    /// the context has no I18nText registered (see AddI18nText) or when it already ran.</summary>
    internal static void PreloadI18nText(this BunitContext ctx)
    {
        if (!ctx.Services.Any(d => d.ServiceType == typeof(I18nTextService))) return;
        var service = ctx.Services.GetRequiredService<I18nTextService>();
        var owner = new TextTableLoader();
        Task.WaitAll(TextTableTypes
            .Select(t => (Task)GetTextTable.MakeGenericMethod(t).Invoke(service, [owner])!)
            .ToArray());
    }

    /// <summary>Renders a component after the texts are loaded, so it never re-renders on its own just to
    /// show them (see the class remarks).</summary>
    internal static IRenderedComponent<TComponent> RenderSettled<TComponent>(
        this BunitContext ctx, Action<ComponentParameterCollectionBuilder<TComponent>>? parameters = null)
        where TComponent : IComponent
    {
        ctx.PreloadI18nText();
        return ctx.Render(parameters);
    }
}
