using SimI.Tests.Client;

namespace SimI.Tests;

/// <summary>The main menu's command line: two rows long, F9 to retrieve a command, and F4 to prompt for one's parameters.</summary>
public class CommandLineTests
{
    private static Key Click(int row, int column) => new CursorKey(row, column);

    private static async Task<TestClient> SignOnAsync(TelnetServer host)
    {
        var client = await TestClient.ConnectAsync(host, null);
        await client.WaitForTextAsync("Sign On");
        await client.PressAsync(Click(6, 53));
        await client.TypeAsync("PRTUSER");
        await client.PressAsync(Click(7, 53));
        await client.TypeAsync("Secret12");
        await client.EnterAsync();
        await client.WaitForTextAsync("IBM i Main Menu");
        return client;
    }

    private static async Task CommandAsync(TestClient client, string command)
    {
        await client.PressAsync(Click(20, 7), new FunctionKey("EraseEof"));
        await client.TypeAsync(command);
        await client.EnterAsync();
    }

    /// <summary>The command line's text, both its rows.</summary>
    private static string CommandLine(TestClient client)
    {
        var lines = client.Text().Split('\n');
        string Line(int i) => (i < lines.Length ? lines[i] : "").PadRight(80);
        // Display attributes show as blanks.
        return System.Text.RegularExpressions.Regex.Replace(Line(19)[6..] + Line(20)[..79], "[\u0080-\u009f]", " ").TrimEnd();
    }

    [Fact]
    public void EveryPromptSimIHasIsACommandDefinitionItReadsWholly()
    {
        var assembly = typeof(Machine).Assembly;
        var prompts = assembly.GetManifestResourceNames().Where(n => n.StartsWith("Prompts/", StringComparison.Ordinal)).ToList();
        Assert.Contains("Prompts/BLDLIB.cmd", prompts);
        foreach (var name in prompts)
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            var definition = SimI.Cl.CommandDefinition.Parse(reader.ReadToEnd());
            Assert.True(definition.Diagnostics.Count == 0, $"{name}: {string.Join("; ", definition.Diagnostics.Select(d => d.Message))}");
            Assert.NotNull(definition.Prompt);
            Assert.All(definition.Parameters, p => Assert.False(string.IsNullOrEmpty(p.Prompt), $"{name} {p.Keyword}"));
        }
    }

    [Fact]
    public async Task ACommandLongerThanARowGoesOnOverTheSecond()
    {
        using var machine = Machine.Open();
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host);
        Assert.Contains("F9=Retrieve", client.Text());

        var command = "RUNSQL SQL('create table qgpl.longtable (a_rather_long_column_name int, another_long_column_name int, third int)')";
        Assert.True(command.Length > 80);
        await CommandAsync(client, command);
        await client.WaitForAsync(_ => machine.Store.Columns("LONGTABLE", "QGPL").Count == 3, "the table");
    }

    [Fact]
    public async Task F9RetrievesTheCommandsBeforeGoingRoundAgainAndEnterRunsOne()
    {
        using var machine = Machine.Open();
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host);

        await client.PressAsync(new FunctionKey("F9"));
        await client.WaitForTextAsync("No command to retrieve.");
        await CommandAsync(client, "CRTLIB LIB(FIRST)");
        await client.WaitForTextAsync("Library FIRST created.");
        await CommandAsync(client, "CRTLIB LIB(SECOND)");
        await client.WaitForTextAsync("Library SECOND created.");

        await client.PressAsync(new FunctionKey("F9"));
        await client.WaitForAsync(c => CommandLine(c) == "CRTLIB LIB(SECOND)", "the last command");
        await client.PressAsync(new FunctionKey("F9"));
        await client.WaitForAsync(c => CommandLine(c) == "CRTLIB LIB(FIRST)", "the one before");
        await client.PressAsync(new FunctionKey("F9"));
        await client.WaitForAsync(c => CommandLine(c) == "CRTLIB LIB(SECOND)", "round to the last again");

        // Enter runs the retrieved command as it is.
        await client.EnterAsync();
        await client.WaitForTextAsync("Library SECOND already exists.");
    }

    [Fact]
    public async Task F4PromptsForAParametersAndEnterRunsTheCommandItMakes()
    {
        using var machine = Machine.Open();
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host);

        await client.PressAsync(Click(20, 7));
        await client.TypeAsync("BLDLIB");
        await client.PressAsync(new FunctionKey("F4"));
        await client.WaitForTextAsync("Build Library (BLDLIB)");
        var screen = client.Text();
        Assert.Contains("Library . . . . .", screen);
        Assert.Contains("*CHANGED", screen);
        Assert.Contains("*KEEP, *RECREATE", screen);

        // F12: back to the command line, with the command as it was.
        await client.PressAsync(new FunctionKey("F12"));
        await client.WaitForAsync(c => c.Text().Contains("IBM i Main Menu") && CommandLine(c) == "BLDLIB", "the command line, as it was");

        // Prompted again, the options changed: Enter runs it, with only what isn't a default.
        await client.PressAsync(new FunctionKey("F4"));
        await client.WaitForTextAsync("Build Library (BLDLIB)");
        // LIB takes two rows (5 and 6); OPTION is on 9 and TABLES on 11.
        await client.PressAsync(Click(9, 37), new FunctionKey("EraseEof"));
        await client.TypeAsync("*ALL");
        await client.PressAsync(Click(11, 37), new FunctionKey("EraseEof"));
        await client.TypeAsync("*RECREATE");
        await client.EnterAsync();
        await client.WaitForTextAsync("no source folder");

        await client.PressAsync(new FunctionKey("F9"));
        await client.WaitForAsync(c => CommandLine(c) == "BLDLIB OPTION(*ALL) TABLES(*RECREATE)", "the command the prompt made");
    }

    [Fact]
    public async Task AQuestionMarkPromptsTooAndARequiredParameterIsAskedFor()
    {
        using var machine = Machine.Open();
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host);

        await CommandAsync(client, "?CRTUSRPRF");
        await client.WaitForTextAsync("Create User Profile (CRTUSRPRF)");
        await client.EnterAsync();
        await client.WaitForTextAsync("Parameter USRPRF required.");
        await client.PressAsync(Click(5, 37));
        await client.TypeAsync("ANA");
        await client.PressAsync(Click(6, 37));
        await client.TypeAsync("Secret99");
        // TEXT keeps its case, so it's quoted.
        await client.PressAsync(Click(7, 37));
        await client.TypeAsync("Ana Lima");
        await client.EnterAsync();
        await client.WaitForTextAsync("IBM i Main Menu");
        await client.WaitForAsync(_ => machine.Store.FindUser("ANA") is { Text: "Ana Lima" }, "the user");

        // A command with no prompt says so, and stays on the command line.
        await client.PressAsync(Click(20, 7), new FunctionKey("EraseEof"));
        await client.TypeAsync("CHGJOB");
        await client.PressAsync(new FunctionKey("F4"));
        await client.WaitForTextAsync("Command CHGJOB can't be prompted");
        Assert.Equal("CHGJOB", CommandLine(client));
    }
}
