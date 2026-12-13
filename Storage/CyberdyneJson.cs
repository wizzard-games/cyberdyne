using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cyberdyne.Storage;

public static class CyberdyneJson
{
    public static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    /// <summary>
    /// Single-line JSON for agent-facing first-call outputs (<c>workspace_index</c>, <c>task_list</c>),
    /// where every byte is paid once per agent. The output is MCP text, never HTML, so the relaxed
    /// encoder keeps quotes and backticks readable instead of <c>'</c> escapes. Null members are left out.
    /// </summary>
    public static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
