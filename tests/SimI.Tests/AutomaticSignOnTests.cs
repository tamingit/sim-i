using static SimI.Tests.NegotiationTests;

namespace SimI.Tests;

/// <summary>
/// Automatic sign-on (RFC 4777 section 5): the client sends USER and a password in NEW-ENVIRON, as plain
/// text or as a DES or SHA-1 substitute made with the server's seed and its own, and the session skips
/// the sign-on screen. The substitutes are the RFC's own examples.
/// </summary>
public sealed class AutomaticSignOnTests
{
    private sealed record Attempt(string Code, string Screen, List<string> Log);

    /// <summary>
    /// Negotiates with <paramref name="environment"/> as the client's NEW-ENVIRON IS, answers the 5250 QUERY
    /// (unless <paramref name="answerQuery"/> is false: then it presses Enter), and returns the startup
    /// response code and the text of the first screen.
    /// </summary>
    private static async Task<Attempt> SignOnAsync(Users users, byte[] serverSeed, byte[] environment, bool answerQuery = true)
    {
        var log = new List<string>();
        await using var host = await TelnetServer.StartAsync(log: line => { lock (log) log.Add(line); }, users: users);
        host.ServerSeeds = () => serverSeed;
        await using var client = await StrictClient.ConnectAsync(host.Port);

        await client.NextAsync();
        await client.SendAsync(Telnet.EncodeNegotiation(NegotiationCommand.Will, TelnetOption.NewEnviron));
        var send = Assert.IsType<TelnetEvent.Subnegotiation>(await client.NextAsync());
        // The seed the client is asked for is the server's.
        Assert.Equal([.. "IBMRSEED"u8, .. serverSeed], send.Data.AsSpan(2, 16).ToArray());
        await client.SendAsync(Telnet.EncodeSubnegotiation(TelnetOption.NewEnviron, environment));
        await client.NextAsync();
        await client.SendAsync(Telnet.EncodeNegotiation(NegotiationCommand.Will, TelnetOption.TerminalType));
        await client.NextAsync();
        await client.SendAsync(Telnet.EncodeSubnegotiation(TelnetOption.TerminalType, [0, .. "IBM-3179-2"u8]));
        for (var i = 0; i < 4; i++) await client.NextAsync();
        await client.AgreeToRecordsAsync();

        var (code, _) = StartupResponse(await client.NextAsync());
        Assert.IsType<TelnetEvent.Record>(await client.NextAsync()); // the 5250 QUERY
        await client.SendAsync(answerQuery ? QueryReply : EnterKey);
        var screen = Assert.IsType<TelnetEvent.Record>(await client.NextAsync());
        lock (log) return new Attempt(code, Ebcdic.Decode(screen.Data), [.. log]);
    }

    /// <summary>A QUERY reply from a display without the enhanced interface.</summary>
    private static readonly byte[] QueryReply = Stream5250.HostRecord(0, [0, 0, 0x88, 0x00, 0x3a, 0xd9, 0x70, 0x80, .. new byte[50]]);

    private static readonly byte[] EnterKey = Stream5250.HostRecord(0, [1, 1, 0xf1]);

    /// <summary>NEW-ENVIRON IS: VAR USER, then USERVARs IBMRSEED and IBMSUBSPW, then any others, escaped.</summary>
    private static byte[] Environment(string user, byte[] clientSeed, byte[] password, params (string Name, string Value)[] others)
    {
        static IEnumerable<byte> Escaped(byte[] bytes) => bytes.SelectMany(b => b <= 3 ? new byte[] { 2, b } : [b]);
        List<byte> data = [0, 0, .. "USER"u8, 1, .. Escaped(System.Text.Encoding.ASCII.GetBytes(user)),
            3, .. "IBMRSEED"u8, 1, .. Escaped(clientSeed), 3, .. "IBMSUBSPW"u8, 1, .. Escaped(password)];
        foreach (var (name, value) in others) data.AddRange([3, .. System.Text.Encoding.ASCII.GetBytes(name), 1, .. System.Text.Encoding.ASCII.GetBytes(value)]);
        return [.. data];
    }

    private static Users UsersOf(int level, string user, string password, bool expired = false) =>
        new(new UserProfile(user, password, expired, false)) { PasswordLevel = level };

    [Theory]
    // RFC 4777 section 5: the exchange's bytes, then the DES and SHA examples of 5.1 and 5.2.
    [InlineData(0, "DUMMYUSR", "DUMMYPW", "7D3E488F18080404", "4E4142334E414233", "DFB0402F22ABA3BA")]
    [InlineData(1, "USER123", "ABCDEFG", "7D4C2319F28004B2", "08BEF662D851F4B1", "5A58BD50E4DD9B5F")]
    [InlineData(2, "USER123", "AbCdEfGh123?+", "3E3A71C78795E5F5", "B1C806D5D377D994", "E7FAB5F034BEDA42E91F439DD07532A24140E3DD")]
    public async Task ASubstitutePasswordSignsOnWithoutTheSignOnScreen(int level, string user, string password, string serverSeed, string clientSeed, string substitute)
    {
        var attempt = await SignOnAsync(UsersOf(level, user, password), Convert.FromHexString(serverSeed),
            Environment(user, Convert.FromHexString(clientSeed), Convert.FromHexString(substitute)));

        Assert.Equal("I902", attempt.Code);
        Assert.Contains("IBM i Main Menu", attempt.Screen);
        Assert.Contains(attempt.Log, l => l.Contains($"automatic sign-on by {user}"));
    }

    [Fact]
    public async Task APlainTextPasswordSignsOnWithAnEmptyOrZeroSeed()
    {
        foreach (var seed in new[] { Array.Empty<byte>(), new byte[8] })
        {
            var attempt = await SignOnAsync(UsersOf(2, "PRTUSER", "Secret12"), Convert.FromHexString("7D3E488F18080404"),
                Environment("prtuser", seed, "Secret12"u8.ToArray()));

            Assert.Equal("I902", attempt.Code);
            Assert.Contains("IBM i Main Menu", attempt.Screen);
            Assert.DoesNotContain(attempt.Log, l => l.Contains("Secret12"));
        }
    }

    [Fact]
    public async Task AClientThatDoesNotAnswerTheQueryIsStillSignedOn()
    {
        var attempt = await SignOnAsync(UsersOf(2, "PRTUSER", "Secret12"), Convert.FromHexString("7D3E488F18080404"),
            Environment("PRTUSER", [], "Secret12"u8.ToArray()), answerQuery: false);

        Assert.Contains("IBM i Main Menu", attempt.Screen);
    }

    [Theory]
    [InlineData("PRTUSER", "Wrong123", false, "0004", "Password not correct for user profile.")]
    [InlineData("NOBODY", "Secret12", false, "0002", "User NOBODY does not exist.")]
    [InlineData("PRTUSER", "Secret12", true, "0005", "Password has expired.")]
    public async Task ARefusedSignOnShowsTheSignOnScreenAndTellsAClientThatAsks(string user, string password, bool expired, string code, string message)
    {
        var users = UsersOf(2, "PRTUSER", "Secret12", expired);
        var seed = Convert.FromHexString("7D3E488F18080404");

        var asked = await SignOnAsync(users, seed, Environment(user, [], System.Text.Encoding.ASCII.GetBytes(password), ("IBMSENDCONFREC", "YES")));
        Assert.Equal(code, asked.Code);
        Assert.Contains("Sign On", asked.Screen);
        Assert.Contains(message, asked.Screen);
        Assert.DoesNotContain(asked.Log, l => l.Contains(password));

        // A client that didn't ask for the result gets the usual code.
        var unasked = await SignOnAsync(users, seed, Environment(user, [], System.Text.Encoding.ASCII.GetBytes(password)));
        Assert.Equal("I902", unasked.Code);
        Assert.Contains("Sign On", unasked.Screen);
    }

    [Fact]
    public async Task ASubstituteMadeWithAnotherServerSeedIsRefused()
    {
        var attempt = await SignOnAsync(UsersOf(0, "DUMMYUSR", "DUMMYPW"), Convert.FromHexString("7D3E488F18080405"),
            Environment("DUMMYUSR", Convert.FromHexString("4E4142334E414233"), Convert.FromHexString("DFB0402F22ABA3BA"), ("IBMSENDCONFREC", "YES")));

        Assert.Equal("0004", attempt.Code);
        Assert.Contains("Sign On", attempt.Screen);
    }

    [Fact]
    public async Task AUserWithoutAPasswordGetsTheSignOnScreen()
    {
        var attempt = await SignOnAsync(UsersOf(2, "PRTUSER", "Secret12"), Convert.FromHexString("7D3E488F18080404"),
            [0, 0, .. "USER"u8, 1, .. "PRTUSER"u8]);

        Assert.Equal("I902", attempt.Code);
        Assert.Contains("Sign On", attempt.Screen);
        Assert.DoesNotContain(attempt.Log, l => l.Contains("automatic sign-on"));
    }
}
