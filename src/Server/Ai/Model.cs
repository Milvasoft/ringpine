using System.Text.Json;

namespace LogServer.Ai;

/// <summary>Modelin çağırabileceği araç. Şema JSON Schema'dır.</summary>
public sealed record ToolSpec(string Name, string Description, JsonElement Schema);
/// <param name="Arguments">Modelin yazdığı ham JSON; çalıştırmadan önce denetlenir.</param>
public sealed record ToolCall(string Id, string Name, string Arguments);
public sealed record ToolAnswer(string Id, string Text, bool Error = false);

/// <summary>Konuşmanın bir parçası: kullanıcının yazısı, modelin cevabı ya da araçların sonucu.</summary>
/// <param name="Raw">Sağlayıcının kendi blokları. Aynı istek zincirinde değiştirilmeden geri gönderilir.</param>
public sealed record Turn(bool User, string Text, IReadOnlyList<ToolCall>? Calls = null, IReadOnlyList<ToolAnswer>? Answers = null, object? Raw = null);

/// <param name="Quick">Kısa işler: model az düşünür.</param>
/// <param name="Finish">Araç çağırma hakkı bitti; model eldekiyle cevap verir.</param>
public sealed record ModelRequest(string System, IReadOnlyList<Turn> Turns, IReadOnlyList<ToolSpec>? Tools = null, int MaxTokens = 16000, bool Quick = false, bool Finish = false);

public enum Stop { End, Tools, Length, Refused }

public sealed record Reply(string Text, IReadOnlyList<ToolCall> Calls, Stop Stop, long Input, long Output, object? Raw = null);

/// <summary>Bir AI sağlayıcısı. Cevap akarken <paramref name="text"/> çağrılır; hatalar <see cref="AiException"/> olarak çıkar.</summary>
public interface IChatModel
{
    Task<Reply> Ask(ModelRequest r, Func<string, Task>? text, CancellationToken ct);
}

/// <param name="code">Arayüzün çevirdiği kod: ai_key_invalid, ai_busy…</param>
/// <param name="detail">Yalnızca sunucu loguna yazılır; sağlayıcının cevabı kullanıcıya gösterilmez.</param>
public sealed class AiException(string code, string detail = "") : Exception(code)
{
    public string Code { get; } = code;
    public string Detail { get; } = detail;
}
