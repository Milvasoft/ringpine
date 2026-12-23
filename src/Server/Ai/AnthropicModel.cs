using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Helpers;
using Anthropic.Models.Beta.Messages;

namespace LogServer.Ai;

/// <summary>Anthropic, resmî istemcisiyle.</summary>
public sealed class AnthropicModel(string key, string model) : IChatModel
{
    private readonly string _key = key;
    private readonly string _model = model;

    public async Task<Reply> Ask(ModelRequest r, Func<string, Task>? text, CancellationToken ct)
    {
        var request = new MessageCreateParams
        {
            Model = _model,
            MaxTokens = r.MaxTokens,
            System = r.System,
            OutputConfig = new BetaOutputConfig { Effort = r.Quick ? Effort.Low : Effort.Medium },
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            Messages = [.. r.Turns.Select(Message)],
        };
        if (r.Tools is { Count: > 0 } tools)
        {
            // Adımlar aynı başlangıcı yineler; önbellek tekrar okunan kısmı ucuzlatır
            request = request with { Tools = [.. tools.Select(t => (BetaToolUnion)Tool(t))], CacheControl = new BetaCacheControlEphemeral() };
            if (r.Finish) request = request with { ToolChoice = new BetaToolChoiceNone() };
        }

        try
        {
            using var client = new AnthropicClient { ApiKey = _key };
            var all = new BetaMessageContentAggregator();
            await foreach (var e in client.Beta.Messages.CreateStreaming(request, ct).CollectAsync(all))
                if (text is not null && e.TryPickContentBlockDelta(out var x) && x.Delta.TryPickText(out var t)) await text(t.Text);
            var m = all.Message();
            var said = new StringBuilder();
            var calls = new List<ToolCall>();
            foreach (var b in m.Content)
            {
                if (b.TryPickText(out var t)) said.Append(t.Text);
                else if (b.TryPickToolUse(out var u)) calls.Add(new(u.ID, u.Name, JsonSerializer.Serialize(u.Input)));
            }

            var stop = m.StopReason?.Raw() switch
            {
                "tool_use" => Stop.Tools,
                "end_turn" or "stop_sequence" => Stop.End,
                "max_tokens" or "model_context_window_exceeded" => Stop.Length,
                "refusal" => Stop.Refused,
                var other => throw new AiException("ai_failed", "stopped: " + other),
            };
            var input = m.Usage.InputTokens + (m.Usage.CacheCreationInputTokens ?? 0) + (m.Usage.CacheReadInputTokens ?? 0);
            // Araçlar yalnızca model bunun için durduysa çalışır; yarım kalan çağrı çalıştırılmaz
            return new(said.ToString(), stop == Stop.Tools ? calls : [], stop, input, m.Usage.OutputTokens, m.Content);
        }
        catch (AnthropicUnauthorizedException) { throw new AiException("ai_key_invalid"); }
        catch (AnthropicNotFoundException) { throw new AiException("ai_model_unknown"); }
        catch (AnthropicRateLimitException) { throw new AiException("ai_busy"); }
        catch (AnthropicIOException e) { throw new AiException("ai_unreachable", e.Message); }
        catch (Exception e) when (e is AnthropicException or JsonException or HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { throw new AiException("ai_failed", e.Message); }
    }

    private static BetaTool Tool(ToolSpec t) => new()
    {
        Name = t.Name,
        Description = t.Description,
        InputSchema = new() { Properties = t.Schema.GetProperty("properties").EnumerateObject().ToDictionary(p => p.Name, p => p.Value), Required = [.. t.Schema.GetProperty("required").EnumerateArray().Select(x => x.GetString()!)] },
        EagerInputStreaming = true,
    };

    private static BetaMessageParam Message(Turn t)
    {
        if (t.Answers is { } a) return new BetaUserMessageParam { Content = (List<BetaContentBlockParam>)[.. a.Select(x => (BetaContentBlockParam)new BetaToolResultBlockParam { ToolUseID = x.Id, Content = x.Text, IsError = x.Error })] };
        if (t.User) return new BetaUserMessageParam { Content = t.Text };
        // Düşünme blokları imzalıdır: olduğu gibi geri gider
        if (t.Raw is IReadOnlyList<BetaContentBlock> raw) return new BetaAssistantMessageParam { Content = (List<BetaContentBlockParam>)[.. raw.Select(b => new BetaContentBlockParam(b.Json))] };
        return new BetaAssistantMessageParam { Content = t.Text };
    }
}
