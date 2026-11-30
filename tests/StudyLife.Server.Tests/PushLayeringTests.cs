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

    private static string StripComments(string source)
        => Regex.Replace(source, @"//[^\r\n]*|/\*.*?\*/", "", RegexOptions.Singleline);
}
