using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using Xunit;

namespace Lazily.Tests;

/// <summary>
/// The replay encoder and failure preview on small random values, against the recursive form they replaced:
/// same bytes, renderings and failures.
/// </summary>
public sealed class ReplayEncodingReferenceTests
{
    [Fact]
    public void RandomValuesEncodeAndRenderAsTheRecursiveWalkDid()
    {
        var random = new Random(20261228);
        var encoded = 0;
        var refused = 0;
        for (var round = 0; round < 20_000; round++)
        {
            var value = Value(random, random.Next(6));
            var expected = Outcome(() => Convert.ToHexString(Recursive.Encode(value)));
            Assert.Equal(expected, Outcome(() => Convert.ToHexString(ReplayEncoding.Bytes(value))));
            Assert.Equal(Recursive.Preview(value), ReplayEncoding.Preview(value));
            if (expected.StartsWith("refused", StringComparison.Ordinal)) refused++;
            else encoded++;
        }

        Assert.True(encoded > 5_000 && refused > 500, $"{encoded} encoded, {refused} refused");
    }

    [Fact]
    public void AnEventPrintsItsPayloadAsARecordDoes()
    {
        Assert.Equal("ReplayEvent { Seq = 1, Name = a, Payload =  }", new ReplayEvent(1, "a").ToString());
        Assert.Equal(
            "ReplayEvent { Seq = 1, Name = a, Payload = ReplayEvent { Seq = 2, Name = b, Payload = 5 } }",
            new ReplayEvent(1, "a", new ReplayEvent(2, "b", 5L)).ToString());
    }

    private static string Outcome(Func<string> encode)
    {
        try
        {
            return encode();
        }
        catch (Exception error) when (error is ReplayEncodingException or InvalidDataException)
        {
            return $"refused {error.GetType().Name}: {error.Message}";
        }
    }

    private static object? Value(Random random, int depth)
    {
        if (depth == 0) return Leaf(random);
        var members = Enumerable.Range(0, random.Next(5)).Select(_ => Value(random, random.Next(depth))).ToArray();
        switch (random.Next(9))
        {
            case 0:
                return members;
            case 1:
                return members.ToList();
            case 2:
                return new HashSet<object?>(members);
            case 3:
                return members.Select((item, index) => (item, index))
                    .ToDictionary(pair => "k" + ((pair.index * 7) % 5), pair => pair.item);
            case 4:
                // Keys that are containers themselves, in a mapping that is only generic.
                return new GenericOnly([.. members.Select(item => KeyValuePair.Create(Value(random, depth - 1), item))]);
            case 5:
                return new ReplayEvent(random.Next(100), "e" + random.Next(3), Value(random, depth - 1));
            case 6:
                return new Hashtable { ["one"] = Value(random, depth - 1), [2] = Value(random, depth - 1) };
            case 7:
                return random.Next(8) == 0 ? Failing(members) : members.Where(_ => true);
            default:
                return new[] { Value(random, depth - 1) };
        }
    }

    private static object? Leaf(Random random) => random.Next(60) switch
    {
        0 => new object(),
        1 => new Hostile(),
        < 6 => null,
        < 11 => random.Next(2) == 0,
        < 16 => (DayOfWeek)random.Next(9),
        < 21 => new byte[random.Next(3)],
        < 26 => (sbyte)-random.Next(9),
        < 31 => ulong.MaxValue - (ulong)random.Next(3),
        < 34 => BigInteger.Pow(10, random.Next(30)),
        < 37 => (float)random.Next(3) / 2,
        < 40 => -0.0 * random.Next(2),
        < 43 => 1.0m * random.Next(3),
        < 46 => new string('é', random.Next(150)),
        < 53 => "ab"[..random.Next(3)],
        _ => (long)random.Next(12),
    };

    private static IEnumerable<object?> Failing(object?[] members)
    {
        foreach (var item in members) yield return item;
        throw new InvalidDataException("no more");
    }

    private sealed class Hostile
    {
        public override string ToString() => throw new InvalidDataException("hostile");
    }

    private sealed class GenericOnly(KeyValuePair<object?, object?>[] entries) : IReadOnlyDictionary<object, object?>
    {
        public int Count => entries.Length;

        public IEnumerable<object> Keys => throw new NotSupportedException();

        public IEnumerable<object?> Values => throw new NotSupportedException();

        public object? this[object key] => throw new NotSupportedException();

        public bool ContainsKey(object key) => throw new NotSupportedException();

        public bool TryGetValue(object key, out object? value) => throw new NotSupportedException();

        public IEnumerator<KeyValuePair<object, object?>> GetEnumerator() =>
            entries.Select(entry => KeyValuePair.Create(entry.Key!, entry.Value)).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The walk with a call per level, as it was.</summary>
    private static class Recursive
    {
        private const int PreviewLimit = 120;

        internal static string Preview(object? value)
        {
            string text;
            try
            {
                text = value switch
                {
                    null => "null",
                    string item => $"\"{item}\"",
                    IEnumerable sequence and not string => "["
                        + string.Join(", ", sequence.Cast<object?>().Select(Preview))
                        + "]",
                    _ => value.ToString() ?? string.Empty,
                };
            }
#pragma warning disable CA1031 // a hostile ToString must not take down the failure message
            catch (Exception)
#pragma warning restore CA1031
            {
                return $"<unrenderable {value?.GetType().Name}>";
            }

            return text.Length > PreviewLimit ? text.Substring(0, PreviewLimit - 1) + "…" : text;
        }

        private static byte[] Frame(char tag, byte[] body)
        {
            using var buffer = new MemoryStream(body.Length + 8);
            buffer.WriteByte((byte)tag);
            var length = Encoding.ASCII.GetBytes(body.Length.ToString(CultureInfo.InvariantCulture));
            buffer.Write(length, 0, length.Length);
            buffer.WriteByte((byte)':');
            buffer.Write(body, 0, body.Length);
            return buffer.ToArray();
        }

        private static byte[] Concat(IEnumerable<byte[]> parts)
        {
            using var buffer = new MemoryStream();
            foreach (var part in parts) buffer.Write(part, 0, part.Length);
            return buffer.ToArray();
        }

        // Ordinal over the ENCODED bytes, not over the source values: mapping keys and set members
        // are not required to be mutually comparable, and two members of different types routinely
        // are not. Their encodings always are.
        private static IEnumerable<byte[]> Ordered(IEnumerable<byte[]> parts) =>
            parts.OrderBy(part => part, ByteOrdinal.Instance);

        internal static byte[] Encode(object? value, string path = "value")
        {
            switch (value)
            {
                case null:
                    return Encoding.ASCII.GetBytes("n0:");
                case bool flag:
                    return Encoding.ASCII.GetBytes(flag ? "b1:1" : "b1:0");
                case Enum item:
                    // The NAME of the enum type is part of the value: two enums that happen to share
                    // an underlying number are not the same observation.
                    return Frame(
                        'e',
                        Concat([
                            Frame('s', Encoding.UTF8.GetBytes(item.GetType().FullName ?? item.GetType().Name)),
                            Frame('s', Encoding.UTF8.GetBytes(item.ToString())),
                        ]));
                case string text:
                    return Frame('s', Encoding.UTF8.GetBytes(text));
                case byte[] bytes:
                    return Frame('y', bytes);
                case sbyte or byte or short or ushort or int or uint or long:
                    return Frame(
                        'i',
                        Encoding.ASCII.GetBytes(
                            Convert.ToInt64(value, CultureInfo.InvariantCulture)
                                .ToString(CultureInfo.InvariantCulture)));
                case ulong unsigned:
                    return Frame('i', Encoding.ASCII.GetBytes(unsigned.ToString(CultureInfo.InvariantCulture)));
                case BigInteger big:
                    return Frame('i', Encoding.ASCII.GetBytes(big.ToString(CultureInfo.InvariantCulture)));
                case float single:
                    return EncodeDouble(single);
                case double real:
                    return EncodeDouble(real);
                case decimal exact:
                    // Its own tag, and its own exact text: a decimal is neither an integer nor the
                    // nearest binary float, and `1.0m` and `1m` are distinct values with distinct bits.
                    return Frame('c', Encoding.ASCII.GetBytes(exact.ToString(CultureInfo.InvariantCulture)));
                case ReplayEvent replayEvent:
                    return Frame(
                        'v',
                        Concat([
                            Encode(replayEvent.Seq, $"{path}.seq"),
                            Encode(replayEvent.Name, $"{path}.name"),
                            Encode(replayEvent.Payload, $"{path}.payload"),
                        ]));
            }

            if (TryEntries(value, out var entries))
            {
                return Frame(
                    'm',
                    Concat(Ordered(entries.Select(entry => Concat([
                        Encode(entry.Key, $"{path}[key]"),
                        Encode(entry.Value, $"{path}[{entry.Key}]"),
                    ])))));
            }

            if (IsSet(value) && value is IEnumerable members)
            {
                return Frame(
                    't',
                    Concat(Ordered(members.Cast<object?>().Select(item => Encode(item, $"{path}{{}}")))));
            }

            if (value is IEnumerable sequence)
            {
                return Frame(
                    'l',
                    Concat(sequence.Cast<object?>()
                        .Select((item, index) => Encode(item, $"{path}[{index}]"))));
            }

            throw new ReplayEncodingException(
                $"{path}: {value.GetType().FullName} has no canonical replay encoding; observe a "
                + "plain value, or a mapping/sequence/set of them, instead — falling back on the "
                + "host's default rendering would report a false divergence on every run");
        }

        private static byte[] EncodeDouble(double value) =>
            // The BIT PATTERN, not the shortest round-trip text: the latter folds distinct NaN
            // payloads together and renders -0.0 and 0.0 alike, both of which are real differences.
            Frame(
                'f',
                Encoding.ASCII.GetBytes(
                    BitConverter.DoubleToInt64Bits(value).ToString("x16", CultureInfo.InvariantCulture)));

        private static bool TryEntries(
            object value,
            out IEnumerable<KeyValuePair<object?, object?>> entries)
        {
            if (value is IDictionary map)
            {
                // Through the DICTIONARY enumerator, not `Cast<DictionaryEntry>()`: a generic
                // Dictionary<,> enumerated as IEnumerable yields KeyValuePair<,>, so the cast throws
                // on exactly the mapping type every observation is built from.
                entries = Entries(map);
                return true;
            }

            if (Implements(value, "IDictionary`2") || Implements(value, "IReadOnlyDictionary`2"))
            {
                // A generic-only dictionary (ImmutableDictionary, for one) still enumerates as
                // KeyValuePair<,>, which is read through its properties rather than by casting to a
                // key/value type this code cannot name.
                entries = ((IEnumerable)value).Cast<object>().Select(Entry);
                return true;
            }

            entries = [];
            return false;
        }

        private static IEnumerable<KeyValuePair<object?, object?>> Entries(IDictionary map)
        {
            var entries = map.GetEnumerator();
            while (entries.MoveNext())
            {
                yield return new KeyValuePair<object?, object?>(entries.Key, entries.Value);
            }
        }

        private static KeyValuePair<object?, object?> Entry(object pair)
        {
            var type = pair.GetType();
            var key = type.GetProperty("Key")?.GetValue(pair);
            var value = type.GetProperty("Value")?.GetValue(pair);
            return new KeyValuePair<object?, object?>(key, value);
        }

        private static bool IsSet(object value) =>
            Implements(value, "ISet`1") || Implements(value, "IReadOnlySet`1");

        private static bool Implements(object value, string interfaceName) =>
            value.GetType().GetInterfaces().Any(item => item.Name == interfaceName);

        private sealed class ByteOrdinal : IComparer<byte[]>
        {
            internal static readonly ByteOrdinal Instance = new();

            public int Compare(byte[]? x, byte[]? y)
            {
                if (ReferenceEquals(x, y)) return 0;
                if (x is null) return -1;
                if (y is null) return 1;
                var shared = Math.Min(x.Length, y.Length);
                for (var index = 0; index < shared; index++)
                {
                    var difference = x[index].CompareTo(y[index]);
                    if (difference != 0) return difference;
                }

                return x.Length.CompareTo(y.Length);
            }
        }
    }
}
