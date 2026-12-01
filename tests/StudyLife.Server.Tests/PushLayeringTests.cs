// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;

namespace StudyLife.Server.Tests;

/// <summary>Callers talk to the push port and the dispatcher, never to the low-level Apple
/// sender: only the adapter in Services/Push/ (and the DI wiring in Program.cs) may name it.</summary>
public class PushLayeringTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "StudyLife.Server")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public void NoServerTypeOutsideThePushFolderAndProgramReferencesApnsSender()
    {
        var serverDir = Path.Combine(FindRepoRoot(), "src", "StudyLife.Server");
        var pushDir = Path.Combine(serverDir, "Services", "Push") + Path.DirectorySeparatorChar;
        var apnsSenderFile = Path.Combine(serverDir, "Services", "ApnsSender.cs");
        var wiring = Path.Combine(serverDir, "Program.cs");
        var reference = new Regex(@"\bApnsSender\b");

        var offenders = Directory.EnumerateFiles(serverDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => !f.StartsWith(pushDir, StringComparison.Ordinal) && f != apnsSenderFile && f != wiring)
            .Where(f => reference.IsMatch(StripComments(File.ReadAllText(f))))
            .Select(f => Path.GetRelativePath(serverDir, f))
            .ToList();

        Assert.True(offenders.Count == 0,
            "Depend on IAppleDevicePush or PushDispatcher instead of ApnsSender: " + string.Join(", ", offenders));
    }

    /// <summary>The relay's client library is used in two places only: the relay adapter(s) in
    /// Services/Push/ send with it, and PushRelayIdentityProvider holds its identity type. The
    /// DI wiring may name it. Everything else talks to the port and the dispatcher.</summary>
    [Fact]
    public void NoServerTypeOutsideThePushFolderTheIdentityProviderAndProgramReferencesTheRelayClientLibrary()
    {
        var serverDir = Path.Combine(FindRepoRoot(), "src", "StudyLife.Server");
        var pushDir = Path.Combine(serverDir, "Services", "Push") + Path.DirectorySeparatorChar;
        var identityProvider = Path.Combine(serverDir, "Services", "PushRelayIdentityProvider.cs");
        var wiring = Path.Combine(serverDir, "Program.cs");
        var reference = new Regex(@"\bPushRelay\.Client\b");

        var offenders = Directory.EnumerateFiles(serverDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => !f.StartsWith(pushDir, StringComparison.Ordinal) && f != identityProvider && f != wiring)
            .Where(f => reference.IsMatch(StripComments(File.ReadAllText(f))))
            .Select(f => Path.GetRelativePath(serverDir, f))
            .ToList();

        Assert.True(offenders.Count == 0,
            "Depend on IRelayDevicePush or PushDispatcher instead of PushRelay.Client: " + string.Join(", ", offenders));
        // And inside the push folder it is the adapter alone: the dispatcher and the fan-out stay
        // free of the library, so another relay client could replace it behind the port.
        var users = Directory.EnumerateFiles(pushDir, "*.cs")
            .Where(f => reference.IsMatch(StripComments(File.ReadAllText(f))))
            .Select(Path.GetFileName)
            .ToList();
        Assert.Equal(["RelayDevicePush.cs"], users);
    }

    private static string StripComments(string source)
        => Regex.Replace(source, @"//[^\r\n]*|/\*.*?\*/", "", RegexOptions.Singleline);
}
