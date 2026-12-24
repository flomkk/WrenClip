// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
namespace WrenClip.Settings;

/// <summary>
/// Public key for the signature of WrenClip updates (ECDSA P-256, SubjectPublicKeyInfo, Base64).
/// As long as it is empty, every verification fails and nothing is started.
/// </summary>
internal static class UpdateKey
{
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEMLTEn+RTWejf3MyKq0FGf7OcfEqayDNJ9Zza8/HS0CIxphru5HYa5XlT8TeQ+D11slHpiGVt35K9xQRDMr6b9A==";

    /// <summary>Only tests set their own key here.</summary>
    internal static string Current { get; set; } = PublicKey;
}
