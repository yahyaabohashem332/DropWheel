using Petal.App.Jobs;
using Petal.App.Localization;
using Petal.Core.Jobs;

namespace Petal.Tests;

/// <summary>What a conversion couldn't keep is said on its finished card, each kind once with its count over all the files.</summary>
[Collection("Language")]
public sealed class JobNoteTests
{
    private static readonly JobNote Nulls = new(2, "{0} empty value was left out: TOML has none", "{0} empty values were left out: TOML has none");

    [Fact]
    public void Notes_join_the_card_counted_over_all_the_files()
    {
        try
        {
            L.Configure(UiLanguage.English);
            var describe = JobRunner.WithNotes(_ => "3.4 MB → 1.1 MB", [Nulls, Nulls with { Count = 1 }])!;
            Assert.Equal("3.4 MB → 1.1 MB · 3 empty values were left out: TOML has none", describe(["a.toml"]));
            Assert.Equal("1 empty value was left out: TOML has none", JobRunner.WithNotes(null, [Nulls with { Count = 1 }])!(["a.toml"]));
            Assert.Null(JobRunner.WithNotes(null, [])!(["a.toml"]));

            L.Configure(UiLanguage.Arabic);
            Assert.Equal("قيمتان فارغتان لم تُكتبا: لا قيم فارغة في TOML", JobRunner.WithNotes(null, [Nulls])!(["a.toml"]));
            Assert.Equal("قُصّت 3 نصوص إلى 32,767 حرفًا، أقصى ما تتسع له خلية Excel",
                JobRunner.WithNotes(null, [new JobNote(3, "{0} text was cut to the 32,767 characters an Excel cell holds", "{0} texts were cut to the 32,767 characters an Excel cell holds")])!(["a.xlsx"]));
        }
        finally
        {
            L.Configure(UiLanguage.English);
        }
    }
}
