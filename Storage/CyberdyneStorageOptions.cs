namespace Cyberdyne.Storage;

public sealed record CyberdyneStorageOptions
{
    public const string DataRootEnvVar = "CYBERDYNE_DATA_ROOT";
    public const string GlobalKbRootEnvVar = "CYBERDYNE_GLOBAL_KB_ROOT";

    public CyberdyneStorageOptions(string dataRoot, string? globalKbRoot = null)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            throw new ArgumentException("Data root is required.", nameof(dataRoot));
        }

        DataRoot = Path.GetFullPath(dataRoot.Trim());
        GlobalKbRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(globalKbRoot)
            ? Path.Combine(DataRoot, "global")
            : globalKbRoot.Trim());
    }

    public string DataRoot { get; }

    public string GlobalKbRoot { get; }

    public static CyberdyneStorageOptions FromEnvironment()
    {
        var configured = Environment.GetEnvironmentVariable(DataRootEnvVar);
        var dataRoot = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cyberdyne")
            : configured;
        var globalKbRoot = Environment.GetEnvironmentVariable(GlobalKbRootEnvVar);
        return new(dataRoot, string.IsNullOrWhiteSpace(globalKbRoot) ? null : globalKbRoot);
    }
}
