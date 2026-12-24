using System.Text;
using System.Text.Json;
using Peekbus.Features.Bus;
using Peekbus.Features.Export;
using Peekbus.Platform;

namespace Peekbus.UnitTests;

public sealed class ExportTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("peekbus-export").FullName;

    private static BusMessage Message(byte[] body, long fullSize = 0, params MessageProperty[] properties) => new()
    {
        Sequence = 7, Enqueued = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero), Body = body, Subject = "OrderPlaced", MessageId = "order-7", DeliveryCount = 10,
        DeadLetterReason = "GatewayTimeout", FullSize = fullSize, Properties = properties,
    };

    private static JsonElement Json(params BusMessage[] messages) => JsonDocument.Parse(Written(ExportFormat.Json, messages)).RootElement;

    private static string Written(ExportFormat format, params BusMessage[] messages)
    {
        using var file = new MemoryStream();
        MessageExport.Write(file, format, messages);
        return Encoding.UTF8.GetString(file.ToArray());
    }

    [Fact]
    public void JsonKeepsAJsonBodyAsItIs()
    {
        const string body = """{ "total": 10.500, "id": 12345678901234567890, "note": "\ud800" }""";
        var text = Written(ExportFormat.Json, Message(Encoding.UTF8.GetBytes(body)));
        Assert.Contains(body, text);
        var message = JsonDocument.Parse(text).RootElement[0];
        Assert.Equal((7, "OrderPlaced", "GatewayTimeout", "2026-03-04T05:06:07Z"),
            (message.GetProperty("sequence").GetInt32(), message.GetProperty("subject").GetString(), message.GetProperty("deadLetterReason").GetString(), message.GetProperty("enqueued").GetString()));
        Assert.False(message.TryGetProperty("sessionId", out _));
    }

    [Theory, InlineData("plain text"), InlineData("{ broken"), InlineData("\"quoted\""), InlineData("42"), InlineData("{} {}"), InlineData("")]
    public void JsonKeepsOtherBodiesAsText(string body) =>
        Assert.Equal(body, Json(Message(Encoding.UTF8.GetBytes(body)))[0].GetProperty("body").GetString());

    [Fact]
    public void BinaryBodiesBecomeBase64()
    {
        byte[] body = [0xFF, 0xFE, 0x00, 0x80];
        var message = Json(Message(body))[0];
        Assert.Equal(("base64", Convert.ToBase64String(body)), (message.GetProperty("bodyEncoding").GetString(), message.GetProperty("body").GetString()));
        Assert.Contains($"{Convert.ToBase64String(body)},base64,", Written(ExportFormat.Csv, Message(body)));
    }

    [Fact]
    public void ABodyCutInsideALetterStaysReadable()
    {
        var message = Json(Message(Encoding.UTF8.GetBytes("price 5€")[..^1], 9_000))[0];
        Assert.Equal(("price 5", 9_000), (message.GetProperty("body").GetString(), message.GetProperty("bodyFullSize").GetInt32()));
    }

    [Fact]
    public void PropertiesKeepTheirTypes()
    {
        var properties = Json(Message("x"u8.ToArray(), 0, new("tries", "3", 3), new("vip", "True", true), new("rate", "NaN", double.NaN), new("shop", "north", "north")))[0].GetProperty("properties");
        Assert.Equal("""{"tries":3,"vip":true,"rate":"NaN","shop":"north"}""", JsonSerializer.Serialize(properties));
    }

    [Fact]
    public void CsvQuotesAndNeverStartsAFormula()
    {
        var text = Written(ExportFormat.Csv, Message("=HYPERLINK(\"http://x\",\"a\")"u8.ToArray()), Message("-5"u8.ToArray()), Message("a\nb"u8.ToArray()));
        Assert.StartsWith("\uFEFFsequence,enqueued,", text);
        Assert.Contains("\"'=HYPERLINK(\"\"http://x\"\",\"\"a\"\")\"", text);
        Assert.Contains(",-5,", text);
        Assert.Contains(",\"a\nb\",", text);
    }

    [Fact]
    public void AFailedExportLeavesTheOldFileAlone()
    {
        var path = Path.Combine(_folder, "messages.json");
        MessageExport.Save(path, ExportFormat.Json, [Message("first"u8.ToArray())]);
        var old = File.ReadAllText(path);
        var clash = Message("x"u8.ToArray(), 0, new MessageProperty("bad", "\ud800"));
        Assert.ThrowsAny<Exception>(() => MessageExport.Save(path, ExportFormat.Json, [clash, null!]));
        Assert.Equal(old, File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_folder));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void TheCrashFileLeavesOutErrorMessagesAndIsShownOnce()
    {
        var crashes = new CrashFile(new AppFolder(Path.Combine(_folder, "home")));
        Assert.Equal("", crashes.Take());
        try
        {
            try
            {
                throw new FormatException("secret body");
            }
            catch (FormatException inner)
            {
                throw new InvalidOperationException("shop-prod password", inner);
            }
        }
        catch (InvalidOperationException failure)
        {
            crashes.Save(failure, DateTimeOffset.UnixEpoch);
        }
        var path = crashes.Take();
        var text = File.ReadAllText(path);
        Assert.Contains("System.InvalidOperationException", text);
        Assert.Contains("Caused by System.FormatException", text);
        Assert.Contains(nameof(TheCrashFileLeavesOutErrorMessagesAndIsShownOnce), text);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("shop-prod", text);
        Assert.Equal("", crashes.Take());
        Assert.True(File.Exists(path));
    }

    public void Dispose() => Directory.Delete(_folder, true);
}
