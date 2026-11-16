using System.Security.Cryptography;
using System.Text;

namespace ArchiveX.Integration.Tests.Release;

/// <summary>Windows' package family name algorithm (used to check the release scripts and the installed package).</summary>
internal static class PackageIdentity
{
    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    public static string PublisherId(string publisher)
    {
        var hash = SHA256.HashData(Encoding.Unicode.GetBytes(publisher));
        var bits = new StringBuilder(65);
        for (var i = 0; i < 8; i++)
        {
            bits.Append(Convert.ToString(hash[i], 2).PadLeft(8, '0'));
        }

        bits.Append('0');
        var id = new StringBuilder(13);
        for (var i = 0; i < 65; i += 5)
        {
            id.Append(Alphabet[Convert.ToInt32(bits.ToString(i, 5), 2)]);
        }

        return id.ToString();
    }

    public static string FamilyName(string name, string publisher) => $"{name}_{PublisherId(publisher)}";
}
