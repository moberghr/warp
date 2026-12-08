using System.Security.Cryptography;
using System.Text;

namespace Warp.Core.Bridging;

// RFC 9562 UUIDv5 of the source address and the message's key: the same message received twice from the same
// source gives the same ReceivedMessage id, on any server. The namespace is fixed: changing it would re-key every
// inbox row and let in-flight redeliveries through.
internal static class BridgeInboxId
{
    private static readonly Guid Namespace = new("6f0d6c7e-3f5b-4d55-9a0e-8f3c3b0b6a41");

    public static Guid Create(string address, string key)
    {
        Span<byte> namespaceBytes = stackalloc byte[16];
        Namespace.TryWriteBytes(namespaceBytes, bigEndian: true, out _);
        var name = Encoding.UTF8.GetBytes($"{address}\n{key}");

        var input = new byte[16 + name.Length];
        namespaceBytes.CopyTo(input);
        name.CopyTo(input, 16);

        // UUIDv5 is defined over SHA-1; it names, it does not protect anything.
#pragma warning disable CA5350, S4790
        var hash = SHA1.HashData(input);
#pragma warning restore CA5350, S4790

        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);

        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
