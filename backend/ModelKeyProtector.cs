using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

public sealed class ModelKeyProtector
{
    public const string Prefix = "enc:v1:";
    readonly IDataProtector _protector;

    public ModelKeyProtector(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector("FinanceApi.ModelProviderKey.v1");
    }

    public bool IsProtected(string? value)
        => !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    public string Protect(string? plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext)) return "";
        if (IsProtected(plaintext)) return plaintext;
        return Prefix + _protector.Protect(plaintext.Trim());
    }

    public string Unprotect(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return "";
        if (!IsProtected(stored)) return stored;
        return _protector.Unprotect(stored[Prefix.Length..]);
    }

    public async Task<int> MigratePlaintextKeysAsync(NpgsqlConnection db)
    {
        var rows = await db.QueryAsync<ModelKeyRow>(
            "SELECT id AS Id,api_key AS ApiKey FROM llm_config WHERE api_key<>''");
        var migrated = 0;
        foreach (var row in rows)
        {
            if (IsProtected(row.ApiKey))
            {
                _ = Unprotect(row.ApiKey); // fail startup if the active key ring cannot decrypt existing secrets
                continue;
            }

            await db.ExecuteAsync("UPDATE llm_config SET api_key=@encrypted WHERE id=@id",
                new { id = row.Id, encrypted = Protect(row.ApiKey) });
            migrated++;
        }
        return migrated;
    }

    sealed record ModelKeyRow(int Id, string ApiKey);
}
