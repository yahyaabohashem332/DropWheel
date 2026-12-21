using System.Security.Cryptography;
using Petal.Recipes;

namespace Petal.Tests;

[Collection("Models")]
public sealed class CustomPetalTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("petal-custom-").FullName;
    private readonly string _saved = CustomPetal.Folder;

    public CustomPetalTests() => CustomPetal.Folder = Path.Combine(_dir, "petals");

    public void Dispose()
    {
        CustomPetal.Folder = _saved;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task The_example_petal_saves_a_files_attributes()
    {
        var manifest = CustomPetal.WriteExample();
        var petal = Assert.Single(CustomPetal.LoadAll());
        Assert.Null(petal.Problem);
        Assert.Equal(manifest, petal.File);
        Assert.Equal("خصائص الملف", petal.DisplayName(arabic: true));

        // A name a shell would take for two commands is just a name here.
        var file = Path.Combine(_dir, "report & calc.txt");
        File.WriteAllText(file, "Petal");
        Assert.True(petal.Takes([file]));
        var run = Assert.Single(petal.Plan([file]));
        Assert.Equal(Path.Combine(_dir, "report & calc attributes.txt"), run.Stdout);
        Assert.Contains("\"" + file + "\"", run.CommandLine);

        var made = await CustomPetal.RunAsync(run);
        Assert.Contains("report & calc.txt", File.ReadAllText(Assert.Single(made)));
    }

    [Fact]
    public async Task Files_that_differ_only_in_extension_get_results_of_their_own()
    {
        CustomPetal.WriteExample();
        var petal = Assert.Single(CustomPetal.LoadAll());
        var png = Path.Combine(_dir, "photo.png");
        var jpg = Path.Combine(_dir, "photo.jpg");
        File.WriteAllText(png, "png");
        File.WriteAllText(jpg, "jpg");
        // As the runner does: each run names its result inside the drop's scope, both before either has written it.
        using (Petal.Core.Jobs.OutputNaming.KeepApart())
        {
            var runs = new[] { petal.Plan([png])[0], petal.Plan([jpg])[0] };
            var first = await Task.Run(() => CustomPetal.RunAsync(runs[0]));
            var second = await Task.Run(() => CustomPetal.RunAsync(runs[1]));
            Assert.NotEqual(Assert.Single(first), Assert.Single(second));
            Assert.Contains("photo.png", File.ReadAllText(first[0]));
            Assert.Contains("photo.jpg", File.ReadAllText(second[0]));
        }
    }

    [Fact]
    public void Broken_petals_say_whats_wrong()
    {
        Directory.CreateDirectory(CustomPetal.Folder);
        File.WriteAllText(Path.Combine(CustomPetal.Folder, "a.json"), """{ "name": "No program", "accepts": ["png"] }""");
        File.WriteAllText(Path.Combine(CustomPetal.Folder, "b.json"), """{ "name": "Missing", "accepts": ["png"], "program": "C:\\nowhere\\tool.exe" }""");
        File.WriteAllText(Path.Combine(CustomPetal.Folder, "c.json"), "{ not json");
        File.WriteAllText(Path.Combine(CustomPetal.Folder, "d.json"), """{ "name": "Mixed", "accepts": ["any"], "program": "certutil", "each": false, "arguments": ["{input}"] }""");
        var petals = CustomPetal.LoadAll();
        Assert.Equal(4, petals.Count);
        Assert.All(petals, p => Assert.NotNull(p.Problem));
        Assert.Contains("program", petals[0].Problem);
        Assert.Contains("wasn't found", petals[1].Problem);
        Assert.False(petals[0].Takes([Path.Combine(_dir, "x.png")]));
    }

    [Fact]
    public void A_petal_with_nulls_in_it_doesnt_take_the_others_away()
    {
        Directory.CreateDirectory(CustomPetal.Folder);
        File.WriteAllText(Path.Combine(CustomPetal.Folder, "a.json"), """{ "name": null, "accepts": null, "program": null, "arguments": null }""");
        File.WriteAllText(Path.Combine(CustomPetal.Folder, "b.json"), """{ "name": "B", "accepts": ["png", null], "program": "certutil", "arguments": ["-dump", null, "{input}"] }""");
        var petals = CustomPetal.LoadAll();
        Assert.Equal(2, petals.Count);
        Assert.Single(petals, p => p.Problem is null);
        Assert.True(petals.Single(p => p.Problem is null).Takes([Path.Combine(_dir, "x.png")]));
    }

    [Fact]
    public void A_batch_file_isnt_run_with_files_names()
    {
        Directory.CreateDirectory(CustomPetal.Folder);
        var batch = Path.Combine(_dir, "tool.cmd");
        File.WriteAllText(batch, "@echo %1");
        File.WriteAllText(Path.Combine(CustomPetal.Folder, "a.json"),
            System.Text.Json.JsonSerializer.Serialize(new { name = "Batch", accepts = new[] { "png" }, program = batch, arguments = new[] { "{input}" } }));
        var petal = Assert.Single(CustomPetal.LoadAll());
        Assert.Contains("batch file", petal.Problem);
        Assert.False(petal.Takes([Path.Combine(_dir, "a&calc&.png")]));
    }

    [Fact]
    public void What_a_program_prints_is_read_in_the_consoles_letters_when_it_isnt_utf8()
    {
        Assert.Equal("صورة.png", CustomPetal.Printed(System.Text.Encoding.UTF8.GetBytes("صورة.png"), 720));
        var console = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(720)!;
        Assert.Equal("صورة.png", CustomPetal.Printed(console.GetBytes("صورة.png"), 720));
    }

    [Fact]
    public void All_files_go_to_one_run_when_asked()
    {
        Directory.CreateDirectory(CustomPetal.Folder);
        var manifest = Path.Combine(CustomPetal.Folder, "join.json");
        File.WriteAllText(manifest, """
            // Comments are allowed.
            { "name": "List", "accepts": ["image", "pdf"], "program": "certutil", "each": false,
              "arguments": ["-dump", "{inputs}"], "stdout": "{name} list.txt" }
            """);
        var petal = CustomPetal.Load(manifest);
        Assert.Null(petal.Problem);
        var files = new[] { Path.Combine(_dir, "a.jpg"), Path.Combine(_dir, "b.pdf") };
        Assert.True(petal.Takes(files));
        Assert.False(petal.Takes([Path.Combine(_dir, "song.mp3")]));
        var run = Assert.Single(petal.Plan(files));
        Assert.Equal(["-dump", files[0], files[1]], run.Arguments);
        // Changing the file changes its fingerprint, so a first-run approval doesn't carry over.
        File.AppendAllText(manifest, " ");
        Assert.NotEqual(petal.Fingerprint, CustomPetal.Load(manifest).Fingerprint);
    }
}
