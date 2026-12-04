// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

using StudyLife.Client.Services;

namespace StudyLife.Shared.Tests;

/// <summary>
/// LocalDate (src/StudyLife.Client/Services/LocalDate.cs, compiled into this project via a
/// &lt;Compile Include&gt; link). The client runs with InvariantGlobalization, so these patterns and
/// the invariant fallback names are the ONLY thing standing between the user and US-formatted
/// dates in all 27 languages - hence tested here rather than left to manual clicking.
/// Static state is reset in the constructor: xunit runs the methods of one class sequentially,
/// and no other test class touches LocalDate.
/// </summary>
public class LocalDateTests
{
    private static readonly DateTime Sample = new(2026, 8, 30, 14, 5, 0); // a Sunday

    public LocalDateTests()
    {
        LocalDate.Language = "de";
        LocalDate.ResetNames();
    }

    [Theory]
    [InlineData("de", "30.08.2026")]
    [InlineData("en", "30/08/2026")]
    [InlineData("nl", "30-08-2026")]
    [InlineData("sv", "2026-08-30")]
    [InlineData("hu", "2026. 08. 30.")]
    [InlineData("ru", "30.08.2026")]
    [InlineData("zh", "2026年8月30日")]
    public void Short_UsesThePatternOfTheActiveLanguage(string language, string expected)
    {
        LocalDate.Language = language;
        Assert.Equal(expected, LocalDate.Short(Sample));
    }

    [Fact]
    public void Short_AcceptsARegionQualifiedLanguageTag()
    {
        LocalDate.Language = "en-GB";
        Assert.Equal("30/08/2026", LocalDate.Short(Sample));
    }

    [Theory]
    [InlineData("de", "30.08.26")]
    [InlineData("en", "30/08/26")]
    [InlineData("sv", "26-08-30")]
    [InlineData("zh", "26年8月30日")]
    public void ShortYear_ShortensTheYearInPlace(string language, string expected)
    {
        LocalDate.Language = language;
        Assert.Equal(expected, LocalDate.ShortYear(Sample));
    }

    [Theory]
    [InlineData("de", "30.08.")]
    [InlineData("en", "30/08")]
    [InlineData("nl", "30-08")]
    [InlineData("sv", "08-30")]
    [InlineData("hu", "08. 30.")]
    [InlineData("zh", "8月30日")]
    public void DayMonth_DropsTheYear(string language, string expected)
    {
        LocalDate.Language = language;
        Assert.Equal(expected, LocalDate.DayMonth(Sample));
    }

    [Theory]
    [InlineData("de", "14:05")]
    [InlineData("fr", "14:05")]
    [InlineData("en", "2:05 PM")]
    public void Time_Is24hEverywhereExceptEnglish(string language, string expected)
    {
        LocalDate.Language = language;
        Assert.Equal(expected, LocalDate.Time(Sample));
    }

    [Fact]
    public void DateAndTime_CombinesDateAndTime()
    {
        LocalDate.Language = "de";
        Assert.Equal("30.08.2026 14:05", LocalDate.DateAndTime(Sample));
    }

    [Theory]
    [InlineData("de", "30.08")]
    [InlineData("en", "30/08")]
    [InlineData("hu", "08. 30")]
    public void AxisDayMonth_DropsOnlyTheTrailingSeparator(string language, string expected)
    {
        LocalDate.Language = language;
        Assert.Equal(expected, LocalDate.AxisDayMonth(Sample));
    }

    [Theory]
    [InlineData("de", "08.26")]
    [InlineData("en", "08/26")]
    [InlineData("nl", "08-26")]
    [InlineData("sv", "26-08")]
    [InlineData("zh", "2026年8月")]
    public void MonthYear_FollowsTheLanguagesDateFamily(string language, string expected)
    {
        LocalDate.Language = language;
        Assert.Equal(expected, LocalDate.MonthYear(Sample));
    }

    [Theory]
    [InlineData("de", "24.08. – 30.08.2026")]
    [InlineData("en", "24/08 – 30/08/2026")]
    public void DayRange_UsesDayMonthAndTheFullEndDate(string language, string expected)
    {
        LocalDate.Language = language;
        Assert.Equal(expected, LocalDate.DayRange(Sample.AddDays(-6), Sample));
    }

    [Theory]
    [InlineData("de", "07:30")]
    [InlineData("en", "7:30 AM")]
    public void Time_OfATimeOfDayFollowsTheSameClock(string language, string expected)
    {
        LocalDate.Language = language;
        Assert.Equal(expected, LocalDate.Time(new TimeSpan(7, 30, 0)));
    }

    [Theory]
    [InlineData("de", 0, "00:00")]
    [InlineData("de", 7, "07:00")]
    [InlineData("de", 24, "24:00")]
    [InlineData("en", 0, "12 AM")]
    [InlineData("en", 7, "7 AM")]
    [InlineData("en", 12, "12 PM")]
    [InlineData("en", 19, "7 PM")]
    [InlineData("en", 24, "12 AM")]
    public void HourMark_Uses12hForEnglishAnd24hElsewhere(string language, int hour, string expected)
    {
        LocalDate.Language = language;
        Assert.Equal(expected, LocalDate.HourMark(hour));
    }

    // SummaryDateLabels lives here (not in its own class) because it reads the same static
    // LocalDate.Language - a second test class would race these tests under xunit's parallelism.

    [Fact]
    public void SummaryDateLabels_FormatTheRawDateInTheUiLanguage()
    {
        LocalDate.Language = "en";
        var monday = new DateTime(2034, 8, 28);

        Assert.Equal("28/08/2034", SummaryDateLabels.Date(monday, "28.08.2034"));
        Assert.Equal("28/08", SummaryDateLabels.DayMonth(monday, "28.08."));
        Assert.Equal("28/08", SummaryDateLabels.AxisDayMonth(monday, "28.08"));
        Assert.Equal("08/34", SummaryDateLabels.MonthYear(monday, "08.34"));
        Assert.Equal("28/08 – 03/09/2034", SummaryDateLabels.WeekRange(monday, "28.08. – 03.09.2034"));
        Assert.Equal("2:00 PM", SummaryDateLabels.Time(monday.AddHours(14), "14:00"));
    }

    [Fact]
    public void SummaryDateLabels_KeepGermanExactlyAsTheServerLabels()
    {
        LocalDate.Language = "de";
        var monday = new DateTime(2034, 8, 28);

        Assert.Equal("28.08.2034", SummaryDateLabels.Date(monday, ""));
        Assert.Equal("28.08.", SummaryDateLabels.DayMonth(monday, ""));
        Assert.Equal("28.08", SummaryDateLabels.AxisDayMonth(monday, ""));
        Assert.Equal("08.34", SummaryDateLabels.MonthYear(monday, ""));
        Assert.Equal("28.08. – 03.09.2034", SummaryDateLabels.WeekRange(monday, ""));
        Assert.Equal("14:00", SummaryDateLabels.Time(monday.AddHours(14), ""));
    }

    [Fact]
    public void SummaryDateLabels_FallBackToTheServerLabelWithoutARawDate()
    {
        LocalDate.Language = "en";

        Assert.Equal("28.08.2034", SummaryDateLabels.Date(null, "28.08.2034"));
        Assert.Equal("–", SummaryDateLabels.WeekRange(null, "–"));
        Assert.Null(SummaryDateLabels.Time(null, null));
    }

    [Fact]
    public void Names_FallBackToInvariantEnglishBeforeAnythingIsLoaded()
    {
        LocalDate.Language = "de";
        Assert.Equal("Sun", LocalDate.Weekday(Sample, true));
        Assert.Equal("Sunday", LocalDate.Weekday(Sample, false));
        Assert.Equal("Aug", LocalDate.MonthName(Sample, true));
        Assert.Equal("August", LocalDate.MonthName(Sample, false));
    }

    [Fact]
    public void WeekdayArraysAreIndexedByDayOfWeek()
    {
        Assert.Equal("Sun", LocalDate.Weekday(DayOfWeek.Sunday, true));
        Assert.Equal("Sat", LocalDate.Weekday(DayOfWeek.Saturday, true));
    }

    [Fact]
    public void MonthNameTakesAOneBasedMonthNumber()
    {
        Assert.Equal("Jan", LocalDate.MonthName(1, true));
        Assert.Equal("December", LocalDate.MonthName(12, false));
    }

    [Fact]
    public void ApplyNames_InstallsTheLoadedNamesAndRaisesTheChangeEvent()
    {
        var raised = 0;
        void Handler() => raised++;
        LocalDate.NamesChanged += Handler;
        try
        {
            var german = GermanNames();
            LocalDate.ApplyNames("de", german);

            Assert.Equal("de", LocalDate.Language);
            Assert.Equal("So", LocalDate.Weekday(Sample, true));
            Assert.Equal("Sonntag", LocalDate.Weekday(Sample, false));
            Assert.Equal("Aug", LocalDate.MonthName(Sample, true));
            Assert.Equal("August", LocalDate.MonthName(Sample, false));
            Assert.Equal(1, raised);

            // Re-applying the very same instance (the loader's per-language cache) must not
            // trigger another render pass.
            LocalDate.ApplyNames("de", german);
            Assert.Equal(1, raised);
        }
        finally
        {
            LocalDate.NamesChanged -= Handler;
        }
    }

    public static TheoryData<DateNames?> MalformedNames() => new()
    {
        null,
        new DateNames([], [], [], []),
        new DateNames(["Sun"], ["Sunday"], ["Jan"], ["January"]),
        // A locale the browser doesn't know can yield blanks - must not reach the markup.
        new DateNames(
            ["", "", "", "", "", "", ""],
            ["a", "b", "c", "d", "e", "f", "g"],
            ["a", "b", "c", "d", "e", "f", "g", "h", "i", "j", "k", "l"],
            ["a", "b", "c", "d", "e", "f", "g", "h", "i", "j", "k", "l"]),
    };

    [Theory]
    [MemberData(nameof(MalformedNames))]
    public void ApplyNames_KeepsTheInvariantNamesWhenTheLoadedSetIsIncomplete(DateNames? names)
    {
        LocalDate.ApplyNames("xx", names);

        Assert.Equal("xx", LocalDate.Language);
        Assert.Equal("Sun", LocalDate.Weekday(Sample, true));
        Assert.Equal("August", LocalDate.MonthName(Sample, false));
    }

    [Fact]
    public void ApplyNames_LaterLanguageSwitchReplacesTheNames()
    {
        LocalDate.ApplyNames("de", GermanNames());
        LocalDate.ApplyNames("fr", FrenchNames());

        Assert.Equal("dim.", LocalDate.Weekday(Sample, true));
        Assert.Equal("août", LocalDate.MonthName(Sample, true));
        Assert.Equal("30/08/2026", LocalDate.Short(Sample));
    }

    private static DateNames GermanNames() => new(
        ["So", "Mo", "Di", "Mi", "Do", "Fr", "Sa"],
        ["Sonntag", "Montag", "Dienstag", "Mittwoch", "Donnerstag", "Freitag", "Samstag"],
        ["Jan", "Feb", "Mrz", "Apr", "Mai", "Jun", "Jul", "Aug", "Sep", "Okt", "Nov", "Dez"],
        ["Januar", "Februar", "März", "April", "Mai", "Juni", "Juli", "August", "September", "Oktober", "November", "Dezember"]);

    private static DateNames FrenchNames() => new(
        ["dim.", "lun.", "mar.", "mer.", "jeu.", "ven.", "sam."],
        ["dimanche", "lundi", "mardi", "mercredi", "jeudi", "vendredi", "samedi"],
        ["janv.", "févr.", "mars", "avr.", "mai", "juin", "juil.", "août", "sept.", "oct.", "nov.", "déc."],
        ["janvier", "février", "mars", "avril", "mai", "juin", "juillet", "août", "septembre", "octobre", "novembre", "décembre"]);
}
