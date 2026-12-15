using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Sezika.UnicodeAudit;

// Persist only the SHA-256 of intersecting state keys, never prompts or answers.
internal readonly record struct Digest(ulong A, ulong B, ulong C, ulong D)
{
    public static Digest Hash(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return MemoryMarshal.Read<Digest>(hash);
    }

    public static Digest State(string state) =>
        Hash(Encoding.UTF8.GetBytes(state.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant()));

    public static Digest Tokens(int[] ids) => Hash(MemoryMarshal.AsBytes(ids.AsSpan()));

    public string Hex()
    {
        Span<byte> hash = stackalloc byte[32];
        MemoryMarshal.Write(hash, in this);
        return Convert.ToHexStringLower(hash);
    }
}

internal sealed record Overlap(long Distinct, long MultiSource, long SplitOverlap,
    long MultiSourceSplitOverlap, long AffectedDevelopmentRows);

// Upper and lower halves are development and training source masks, respectively.
internal sealed class OverlapIndex
{
    private readonly record struct Entry(ulong Mask, int Development);
    private readonly Dictionary<Digest, Entry>[] stripes =
        Enumerable.Range(0, 256).Select(_ => new Dictionary<Digest, Entry>()).ToArray();

    public void Add(Digest key, int source, bool development)
    {
        if (source is < 0 or >= 32) throw new InvalidDataException("Source mask bound.");
        var stripe = stripes[(byte)key.A];
        var bit = 1UL << (source + (development ? 32 : 0));
        lock (stripe)
        {
            var prior = stripe.GetValueOrDefault(key);
            stripe[key] = new(prior.Mask | bit, prior.Development + (development ? 1 : 0));
        }
    }

    public Overlap Summarize(Action check, TextWriter? overlapKeys = null)
    {
        long distinct = 0, sources = 0, splits = 0, both = 0, affected = 0;
        foreach (var stripe in stripes)
        {
            check();
            // All writers have completed. Entries are bounded by the physical corpus row count.
            foreach (var (key, entry) in stripe)
            {
                if (++distinct > Audit.PhysicalRows) throw new InvalidDataException("Index row limit.");
                if ((distinct & 8191) == 0) check();
                uint train = (uint)entry.Mask, development = (uint)(entry.Mask >> 32);
                var multi = BitOperations.PopCount(train | development) > 1;
                if (multi) sources++;
                if (train == 0 || development == 0) continue;
                splits++;
                if (multi) both++;
                affected += entry.Development;
                overlapKeys?.WriteLine(key.Hex());
            }
        }
        return new(distinct, sources, splits, both, affected);
    }
}
