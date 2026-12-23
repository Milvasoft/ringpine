using System.Text.Encodings.Web;
using System.Text.Json;

namespace LogServer;

public static class Json
{
    /// <summary>Türkçe karakterleri ve tırnakları gereksiz kaçışlamadan yazar.</summary>
    public static readonly JsonSerializerOptions Relaxed = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
