namespace BusyLight.Core.Config;

/// <summary>
/// Encrypts sensitive settings before they are written to the database.
/// The Windows app supplies a DPAPI (current user) implementation.
/// </summary>
public interface IValueProtector
{
    string Protect(string plainText);
    string Unprotect(string protectedText);
}

/// <summary>No encryption. For unit tests only.</summary>
public sealed class PassthroughProtector : IValueProtector
{
    public string Protect(string plainText) => plainText;
    public string Unprotect(string protectedText) => protectedText;
}
