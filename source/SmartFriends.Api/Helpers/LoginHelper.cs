using SmartFriends.Api.Models;
using System.Security.Cryptography;
using System.Text;

namespace SmartFriends.Api.Helpers;

public static class LoginHelper
{
    public static string CalculateDigest(string password, SaltInfo info)
    {
        using var sha256 = SHA256.Create();
        using var sha1 = SHA1.Create();
        var hashedPassword = GetHash(sha256, password, info.Salt);
        return GetHash(sha1, hashedPassword, info.SessionSalt);
    }

    private static string GetHash(HashAlgorithm algorithm, string password, string salt)
    {
        var saltArray = Convert.FromBase64String(salt);
        var passwordArray = Encoding.UTF8.GetBytes(password);

        var pasConSalt = new byte[saltArray.Length + passwordArray.Length];
        Array.Copy(passwordArray, pasConSalt, passwordArray.Length);
        Array.Copy(saltArray, 0, pasConSalt, passwordArray.Length, saltArray.Length);
        var cryptHash = algorithm.ComputeHash(pasConSalt);
        return Convert.ToBase64String(cryptHash);
    }
}
