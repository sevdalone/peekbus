using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Peekbus.Features.Bus;
using Peekbus.Features.Plans;
using Peekbus.Platform;

namespace Peekbus.Features.Removed;

public sealed record CopyHeader(BusEntity Entity, Shelf Shelf, PlanAction Action);

public sealed record KeptBatch(string Id, DateTimeOffset When)
{
    public CopyHeader? Header { get; init; }
    public int Saved { get; init; }
    public int? Removed { get; init; }
    public IReadOnlySet<int> Sent { get; init; } = new HashSet<int>();
    public DateTimeOffset? SentAt { get; init; }
    public string Problem { get; init; } = "";

    public int Left => Saved - Sent.Count;
    public int Unsure => Removed is { } removed ? Math.Max(0, Saved - removed) : Saved;
    public DateTimeOffset Until => When + Copies.KeptFor;
}

internal sealed record SentMark(DateTimeOffset When, List<int> Indexes);

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(CopyHeader))]
[JsonSerializable(typeof(SentMark))]
[JsonSerializable(typeof(int))]
internal sealed partial class CopyJson : JsonSerializerContext;

public sealed class Copies(AppFolder folder, ISecretStore secrets, TimeProvider clock, string connection)
{
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(7);
    public const long MostBytes = 1L << 30;
    private const string Place = "removed";
    private const string Extension = ".copy";
    private const string KeyName = "removed-messages";
    private const int KeyBytes = 32;

    private string Home => Path.Combine(folder.Root, Place, connection);

    public long Most { get; init; } = MostBytes;
    public bool Any => Files(Home).Any();

    private static IEnumerable<string> Files(string place) => Directory.Exists(place) ? Directory.EnumerateFiles(place, $"*{Extension}") : [];

    public CopyBatch Begin(CopyHeader header)
    {
        try
        {
            var id = $"{clock.GetUtcNow().ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}";
            return new CopyBatch(Home, id, Key(), header, Most);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or SecretStoreException or FormatException)
        {
            throw new CopyFailedException($"Peekbus couldn’t prepare the copy, so it changed nothing. {failure.Message}");
        }
    }

    private byte[] Key()
    {
        if (Known() is { } known) return known;
        var home = Path.Combine(folder.Root, Place);
        AppFolder.MakePrivate(home);
        using var turn = new FileStream(Path.Combine(home, "key.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (Known() is { } made) return made;
        if (Directory.EnumerateDirectories(home).SelectMany(Files).Any()) throw new SecretStoreException("Your system’s keychain didn’t give Peekbus the key of the copies you already have.");
        var key = RandomNumberGenerator.GetBytes(KeyBytes);
        secrets.Save(KeyName, Convert.ToBase64String(key));
        return Known() is { } kept && kept.AsSpan().SequenceEqual(key) ? key : throw new SecretStoreException("Your system’s keychain didn’t keep the key.");
    }

    private byte[]? Known()
    {
        try
        {
            return Convert.FromBase64String(secrets.Read(KeyName)) is { Length: KeyBytes } key ? key : null;
        }
        catch (Exception missing) when (missing is SecretStoreException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    public IReadOnlyList<KeptBatch> List()
    {
        var files = Files(Home).ToList();
        if (files.Count == 0) return [];
        var key = Known();
        var now = clock.GetUtcNow();
        return [.. files.Select(f => Open(Path.GetFileNameWithoutExtension(f), key)).Where(b => b.Until > now).OrderByDescending(b => b.When)];
    }

    public KeptBatch? Find(string id) => List().FirstOrDefault(b => b.Id == id);

    private KeptBatch Open(string id, byte[]? key)
    {
        var batch = new KeptBatch(id, TimeOf(id));
        if (key is null) return batch with { Problem = "Your system’s keychain didn’t give Peekbus the key." };
        try
        {
            using var file = new CopyFile(PathOf(id), id, key, false);
            var sent = new HashSet<int>();
            foreach (var part in file.Parts)
                batch = part.Kind switch
                {
                    PartKind.Header => batch with { Header = JsonSerializer.Deserialize(file.Read(part), CopyJson.Default.CopyHeader) },
                    PartKind.Messages => batch with { Saved = batch.Saved + part.Count },
                    PartKind.End => batch with { Removed = JsonSerializer.Deserialize(file.Read(part), CopyJson.Default.Int32) },
                    PartKind.Sent when JsonSerializer.Deserialize(file.Read(part), CopyJson.Default.SentMark) is { } mark && Mark(mark) => batch with { SentAt = mark.When, Sent = sent },
                    _ => batch,
                };
            return batch.Header is null ? batch with { Problem = "The file is damaged." } : batch;

            bool Mark(SentMark mark)
            {
                sent.UnionWith(mark.Indexes);
                return true;
            }
        }
        catch (Exception broken) when (broken is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return batch with { Header = null, Problem = "The file is damaged or can’t be read." };
        }
    }

    public async Task<BatchOutcome> SendAgain(IBus bus, KeptBatch batch, BusEntity entity, IProgress<int> progress, CancellationToken cancel)
    {
        var done = 0;
        try
        {
            using var file = await Task.Run(() => new CopyFile(PathOf(batch.Id), batch.Id, Known() ?? throw new SecretStoreException("Your system’s keychain didn’t give Peekbus the key."), true), CancellationToken.None);
            var first = 0;
            var sent = file.Parts.Where(p => p.Kind == PartKind.Sent).SelectMany(p => JsonSerializer.Deserialize(file.Read(p), CopyJson.Default.SentMark)!.Indexes).ToHashSet();
            foreach (var part in file.Parts.Where(p => p.Kind == PartKind.Messages).ToList())
            {
                if (cancel.IsCancellationRequested) return new BatchOutcome(done, 0, 0, "Stopped before finishing.");
                var start = first;
                first += part.Count;
                List<int> waiting = [.. Enumerable.Range(start, part.Count).Where(i => !sent.Contains(i))];
                if (waiting.Count == 0) continue;
                var messages = await Task.Run(() => CopyFile.Split(file.Read(part)), CancellationToken.None);
                var before = done;
                var answer = await bus.SendAgain(entity, [.. waiting.Select(i => messages[i - start])], new Step(count => progress.Report(before + count)), cancel);
                done += answer.Sent.Count;
                if (answer.Sent.Count > 0) await Task.Run(() => file.Add(PartKind.Sent, answer.Sent.Count, JsonSerializer.SerializeToUtf8Bytes(new SentMark(clock.GetUtcNow(), [.. answer.Sent.Select(i => waiting[i])]), CopyJson.Default.SentMark)), CancellationToken.None);
                if (answer.Problem.Length > 0) return new BatchOutcome(done, 0, 0, answer.Problem);
            }
            return new BatchOutcome(done, 0, 0, "");
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or SecretStoreException)
        {
            return new BatchOutcome(done, 0, 0, $"Peekbus couldn’t use the copy. {(failure is CryptographicException ? "The file is damaged." : failure.Message)}");
        }
        catch (Exception failure) when (Shell.Friendly.Expected(failure) || failure is OperationCanceledException)
        {
            return new BatchOutcome(done, 0, 0, failure is OperationCanceledException ? "Stopped before finishing." : Shell.Friendly.Explain(failure));
        }
    }

    private sealed class Step(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    public void Delete(string id) => File.Delete(PathOf(id));

    public void DeleteAll()
    {
        if (Directory.Exists(Home)) Directory.Delete(Home, true);
    }

    public static void DeleteOld(AppFolder folder, IEnumerable<string>? connections, DateTimeOffset now)
    {
        var home = Path.Combine(folder.Root, Place);
        if (!Directory.Exists(home)) return;
        var known = connections?.ToHashSet();
        foreach (var place in Directory.GetDirectories(home))
        {
            try
            {
                if (known?.Contains(Path.GetFileName(place)) == false) Directory.Delete(place, true);
                else foreach (var file in Files(place).Where(f => TimeOf(Path.GetFileNameWithoutExtension(f)) + KeptFor <= now).ToList()) File.Delete(file);
            }
            catch (Exception busy) when (busy is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static DateTimeOffset TimeOf(string id) =>
        long.TryParse(id.Split('-')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var time) && time < 253_402_300_799_999 ? DateTimeOffset.FromUnixTimeMilliseconds(time) : default;

    private string PathOf(string id) => Path.Combine(Home, id + Extension);
}

public sealed class CopyBatch(string home, string id, byte[] key, CopyHeader header, long most) : IDisposable
{
    private readonly Lock _gate = new();
    private CopyFile? _file;

    public string Id => id;
    public int Saved { get; private set; }

    public Task Keep(IReadOnlyList<ReadOnlyMemory<byte>> messages) => Task.Run(() => Add(messages));

    private void Add(IReadOnlyList<ReadOnlyMemory<byte>> messages)
    {
        lock (_gate)
        {
            try
            {
                if (_file is null)
                {
                    AppFolder.MakePrivate(home);
                    _file = CopyFile.Create(Path.Combine(home, $"{id}.copy"), id, key);
                    _file.Add(PartKind.Header, 0, JsonSerializer.SerializeToUtf8Bytes(header, CopyJson.Default.CopyHeader));
                }
                if (_file.Length + messages.Sum(m => (long)m.Length) > most) throw new CopyFailedException($"The copy reached {most >> 20:N0} MB, the most Peekbus keeps at once, so it stopped. Start again to keep the next part.");
                _file.AddMessages(messages);
                Saved += messages.Count;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or CryptographicException)
            {
                throw new CopyFailedException($"Peekbus couldn’t save a copy, so it stopped. {failure.Message}");
            }
        }
    }

    public void Finish(int removed)
    {
        lock (_gate)
        {
            if (Saved == 0) return;
            try
            {
                _file?.Add(PartKind.End, 0, JsonSerializer.SerializeToUtf8Bytes(removed, CopyJson.Default.Int32));
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public void Dispose()
    {
        _file?.Dispose();
        if (_file is not null && Saved == 0) File.Delete(Path.Combine(home, $"{id}.copy"));
        CryptographicOperations.ZeroMemory(key);
    }
}

internal enum PartKind : byte { Header = 1, Messages, End, Sent }

internal readonly record struct CopyPart(PartKind Kind, int Count, int Index, long At, int Size);

internal sealed class CopyFile : IDisposable
{
    private const int Lead = 9;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int MostInPart = 16 * 1024 * 1024;
    private static readonly byte[] Magic = "PEEKBUS1"u8.ToArray();

    private readonly FileStream _file;
    private readonly AesGcm _lock;
    private readonly byte[] _id;
    private readonly List<CopyPart> _parts = [];
    private long _end;

    private CopyFile(FileStream file, string id, byte[] key) => (_file, _lock, _id) = (file, new AesGcm(key, TagBytes), Encoding.UTF8.GetBytes(id));

    public CopyFile(string path, string id, byte[] key, bool maySend) : this(new FileStream(path, FileMode.Open, maySend ? FileAccess.ReadWrite : FileAccess.Read, maySend ? FileShare.Read : FileShare.ReadWrite), id, key)
    {
        try
        {
            Scan();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public IReadOnlyList<CopyPart> Parts => _parts;
    public long Length => _end;

    public static CopyFile Create(string path, string id, byte[] key)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.Read };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var file = new CopyFile(new FileStream(path, options), id, key);
        file._file.Write(Magic);
        file._end = Magic.Length;
        return file;
    }

    private void Scan()
    {
        Span<byte> magic = stackalloc byte[Magic.Length];
        if (_file.ReadAtLeast(magic, Magic.Length, false) < Magic.Length || !magic.SequenceEqual(Magic)) throw new InvalidDataException("This isn’t a copy Peekbus can read.");
        _end = Magic.Length;
        Span<byte> lead = stackalloc byte[Lead];
        while (_end + Lead + NonceBytes + TagBytes <= _file.Length)
        {
            _file.Position = _end;
            _file.ReadExactly(lead);
            var (count, size) = (BinaryPrimitives.ReadInt32LittleEndian(lead[1..]), BinaryPrimitives.ReadInt32LittleEndian(lead[5..]));
            if (size < 0 || count < 0) throw new InvalidDataException("The file is damaged.");
            var next = _end + Lead + NonceBytes + TagBytes + size;
            if (next > _file.Length) return;
            _parts.Add(new CopyPart((PartKind)lead[0], count, _parts.Count, _end, size));
            _end = next;
        }
    }

    public void AddMessages(IReadOnlyList<ReadOnlyMemory<byte>> messages)
    {
        Span<byte> size = stackalloc byte[4];
        for (var at = 0; at < messages.Count;)
        {
            using var buffer = new MemoryStream();
            var count = 0;
            for (; at < messages.Count && (count == 0 || buffer.Length + messages[at].Length <= MostInPart); at++, count++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(size, messages[at].Length);
                buffer.Write(size);
                buffer.Write(messages[at].Span);
            }
            Add(PartKind.Messages, count, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        }
    }

    public static IReadOnlyList<ReadOnlyMemory<byte>> Split(byte[] content)
    {
        var messages = new List<ReadOnlyMemory<byte>>();
        for (var at = 0; at < content.Length;)
        {
            var size = BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(at));
            messages.Add(content.AsMemory(at + 4, size));
            at += 4 + size;
        }
        return messages;
    }

    public void Add(PartKind kind, int count, ReadOnlySpan<byte> content)
    {
        var part = new CopyPart(kind, count, _parts.Count, _end, content.Length);
        var whole = new byte[Lead + NonceBytes + TagBytes + content.Length];
        var place = whole.AsSpan();
        WriteLead(place, part);
        RandomNumberGenerator.Fill(place.Slice(Lead, NonceBytes));
        _lock.Encrypt(place.Slice(Lead, NonceBytes), content, place[(Lead + NonceBytes + TagBytes)..], place.Slice(Lead + NonceBytes, TagBytes), Bond(part));
        try
        {
            _file.SetLength(_end);
            _file.Position = _end;
            _file.Write(whole);
            _file.Flush(true);
        }
        catch (IOException)
        {
            try
            {
                _file.SetLength(_end);
            }
            catch (IOException)
            {
            }
            throw;
        }
        _parts.Add(part);
        _end += whole.Length;
    }

    public byte[] Read(CopyPart part)
    {
        var stored = new byte[NonceBytes + TagBytes + part.Size];
        _file.Position = part.At + Lead;
        _file.ReadExactly(stored);
        var content = new byte[part.Size];
        _lock.Decrypt(stored.AsSpan(0, NonceBytes), stored.AsSpan(NonceBytes + TagBytes), stored.AsSpan(NonceBytes, TagBytes), content, Bond(part));
        return content;
    }

    private static void WriteLead(Span<byte> place, CopyPart part)
    {
        place[0] = (byte)part.Kind;
        BinaryPrimitives.WriteInt32LittleEndian(place[1..], part.Count);
        BinaryPrimitives.WriteInt32LittleEndian(place[5..], part.Size);
    }

    private byte[] Bond(CopyPart part)
    {
        var bond = new byte[_id.Length + 4 + Lead];
        _id.CopyTo(bond, 0);
        BinaryPrimitives.WriteInt32LittleEndian(bond.AsSpan(_id.Length), part.Index);
        WriteLead(bond.AsSpan(_id.Length + 4), part);
        return bond;
    }

    public void Dispose()
    {
        _file.Dispose();
        _lock.Dispose();
    }
}
