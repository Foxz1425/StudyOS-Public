// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using StudyLife.Client.Components.Classroom;
using StudyLife.Shared.CoreOnly;
using static StudyLife.Client.Tests.Classroom.ClassroomTestFixtures;

namespace StudyLife.Client.Tests.Classroom;

/// <summary>
/// Writes browser-harness fixtures from the real C# payload builder when the test runner is given
/// STUDYOS_U1_FIXTURE_DIR. Normal test runs do nothing. The harness lives outside wwwroot and is
/// never shipped by the Blazor client.
/// </summary>
public class ClassroomHarnessFixtureGenerator
{
    [Fact]
    public void WriteFixtures_WhenRequestedByTheHarness()
    {
        var directory = Environment.GetEnvironmentVariable("STUDYOS_U1_FIXTURE_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);

        var labels = new Dictionary<string, string>();
        var payloads = new Dictionary<string, ClassroomPresentation>();
        void Add(string id, string label, ClassroomPresentation payload)
        {
            labels[id] = label;
            payloads[id] = payload;
        }

        Add("math-1020", "10:20 数学课中 · 纸白", Present(At(10, 20), snap: true));
        Add("before-class", "09:30 数学课前", Present(At(9, 30), snap: true));
        Add("before-long", "07:00 距上课超过 99 分钟", Present(At(7, 0), snap: true));
        Add("wrapup", "10:46 数学收尾", Present(At(10, 46), snap: true));
        Add("break-1051", "10:51 课间闭环", Present(At(10, 51), snap: true));
        Add("english-1056", "10:56 英语课中", Present(At(10, 56), snap: true));
        Add("after-school", "11:31 放学", Present(At(11, 31), snap: true));
        Add("after-end-bell", "11:30 最后一节下课铃",
            Present(At(11, 30), EndBell(At(11, 30)), snap: false));

        Add("timeline-near-end", "10:49:56 数学课末（等待到点）", Present(At(10, 49, 56), snap: true));
        Add("timeline-end-bell", "10:50 数学下课 · 开环响铃",
            Present(At(10, 50), EndBell(At(10, 50)), snap: false));
        Add("timeline-start-bell", "10:55 英语上课 · 交叉双环响铃",
            Present(At(10, 55), StartBell(At(10, 55), "英语", fromRest: true), snap: false));

        var gapDay = Snapshot(classes:
        [
            new("s:10", At(10, 0), At(10, 30), "语文", null, "文言文", "先读原文", null, null),
            new("s:11", At(11, 0), At(11, 30), "物理", null, "力学", "先画受力图", null, null),
        ]);
        Add("preparation", "10:56 物理预备", Present(At(10, 56), snapshot: gapDay, snap: true));

        var lunchClasses = new ClassOccurrence[]
        {
            EnglishClass,
            new("s:3", At(13, 55), At(14, 40), "化学", null, "化学平衡", "先写反应式", null, null),
        };
        Add("lunch", "13:20 午休", Present(At(13, 20), classes: lunchClasses,
            lunch: new LunchWindow(At(13, 0), At(13, 45)), snap: true));
        var lunchOnly = new ClassOccurrence[]
        {
            new("s:1", At(10, 0), At(10, 50), "数学", null, "立体几何", "错题", null, null),
        };
        Add("lunch-last", "13:10 午休无下一节", Present(At(13, 10), classes: lunchOnly,
            lunch: new LunchWindow(At(13, 0), At(13, 45)), snap: true));

        Add("no-class", "完整学习日无课", Present(At(10, 20), snapshot: Snapshot(classes: []), snap: true));
        Add("unknown", "状态未知", ClassroomPresentationBuilder.Unavailable(
            null, "网络不可用，正在重试", 1, true, At(10, 20)));

        var expired = ClassroomClock.Evaluate(
            Snapshot(), new DateTimeOffset(2026, 12, 19, 1, 0, 0, Shanghai)).Status;
        Add("expired", "课表过期", ClassroomPresentationBuilder.Build(expired, null, 1, true));

        var longClass = new ClassOccurrence[]
        {
            new("s:long", At(10, 0), At(10, 50), "数学", "示例主讲",
                "立体几何中的空间向量与二面角综合应用", "先独立重做三道立体几何错题，标出第一处卡点再核对步骤",
                "示例主讲", "verified"),
        };
        Add("long-title", "长标题与长第一步", Present(At(10, 20), classes: longClass, snap: true));

        var manifest = new
        {
            generatedFrom = "ClassroomPresentationBuilder with real D7 ClassroomClock statuses; official handoff timeline as test fixture",
            labels,
            payloads,
        };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        File.WriteAllText(Path.Combine(directory, "manifest.json"),
            JsonSerializer.Serialize(manifest, options));
    }
}
