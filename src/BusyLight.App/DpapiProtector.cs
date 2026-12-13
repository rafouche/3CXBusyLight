using System.Security.Cryptography;
using System.Text;
using BusyLight.Core.Config;

namespace BusyLight.App;

/// <summary>
/// Windows DPAPI, current-user scope. The stored API key can only be decrypted by the same Windows
/// user on the same PC, so a copied config.db is useless elsewhere.
/// </summary>
internal sealed class DpapiProtector : IValueProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("3CXBusyLight.v1");

    public string Protect(string plainText) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plainText), Entropy, DataProtectionScope.CurrentUser));

    public string Unprotect(string protectedText) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedText), Entropy, DataProtectionScope.CurrentUser));
}
