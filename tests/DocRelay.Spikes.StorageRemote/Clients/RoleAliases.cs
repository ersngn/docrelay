namespace DocRelay.Spikes.StorageRemote.Clients;

/// <summary>The Phase 1 runtime and test roles R1–R12 (runbook §4.1). Human permission sets are not roles.</summary>
public enum RoleAlias
{
    Upl,
    UplAlt,
    Sv,
    SvDisc,
    Pe,
    Dl,
    Api,
    Del,
    Obs,
    Gp,
    Kp,
    KpNoDecrypt,
}

public static class RoleAliases
{
    private static readonly (RoleAlias Alias, string Name, string RoleName)[] Table =
    [
        (RoleAlias.Upl, "upl", "drtest-upload-signer"),
        (RoleAlias.UplAlt, "upl-alt", "drtest-upload-signer-alt"),
        (RoleAlias.Sv, "sv", "drtest-scan-verify"),
        (RoleAlias.SvDisc, "sv-disc", "drtest-scan-verify-disc"),
        (RoleAlias.Pe, "pe", "drtest-promote-export"),
        (RoleAlias.Dl, "dl", "drtest-download-signer"),
        (RoleAlias.Api, "api", "drtest-api-composite"),
        (RoleAlias.Del, "del", "drtest-deletion"),
        (RoleAlias.Obs, "obs", "drtest-observer"),
        (RoleAlias.Gp, "gp", "drtest-grant-probe"),
        (RoleAlias.Kp, "kp", "drtest-kms-probe"),
        (RoleAlias.KpNoDecrypt, "kp-nodecrypt", "drtest-kms-probe-nodecrypt"),
    ];

    public static IReadOnlyList<RoleAlias> All { get; } = Table.Select(t => t.Alias).ToList();

    /// <summary>Safe evidence alias (no ARN).</summary>
    public static string Name(RoleAlias alias) => Table.Single(t => t.Alias == alias).Name;

    public static string RoleName(RoleAlias alias) => Table.Single(t => t.Alias == alias).RoleName;

    public static bool TryParse(string name, out RoleAlias alias)
    {
        foreach (var entry in Table)
        {
            if (string.Equals(entry.Name, name, StringComparison.Ordinal))
            {
                alias = entry.Alias;
                return true;
            }
        }

        alias = default;
        return false;
    }
}
