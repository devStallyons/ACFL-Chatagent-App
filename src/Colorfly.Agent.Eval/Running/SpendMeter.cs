using System.Collections.Concurrent;
using Colorfly.Agent.Core.Cost;
using Colorfly.Agent.Core.Llm;
using Colorfly.Agent.Core.Runs;
using Microsoft.Extensions.AI;

namespace Colorfly.Agent.Eval.Running;

/// <summary>Adds up what the model calls of this evaluation cost, while they are made.</summary>
internal sealed class SpendMeter
{
    private readonly ConcurrentDictionary<RunId, (LlmUsage Usage, decimal Usd)> runs = new();
    private readonly Lock gate = new();
    private decimal spent;

    /// <summary>Price of the model. While it is null every call fails, so that nothing is spent unseen.</summary>
    public ModelPrice? Price { get; set; }

    public decimal SpentUsd
    {
        get
        {
            lock (gate)
            {
                return spent;
            }
        }
    }

    public (LlmUsage Usage, decimal Usd) Of(RunId run) => runs.GetValueOrDefault(run, (new(0, 0, 0, 0), 0));

    public void RequirePrice()
    {
        if (Price is null)
        {
            throw new InvalidOperationException("There is no price for the model.");
        }
    }

    public void Add(RunId run, LlmUsage usage)
    {
        var usd = Price is not { } price ? 0 : (1 + price.RegionalPremium) / 1_000_000
            * ((usage.Input * price.InputPerMTok) + (usage.CacheRead * price.CacheReadPerMTok)
                + (usage.CacheWrite * price.CacheWritePerMTok) + (usage.Output * price.OutputPerMTok));
        runs.AddOrUpdate(run, (usage, usd), (_, before) => (LlmUsage.Add(before.Usage, usage), before.Usd + usd));
        lock (gate)
        {
            spent += usd;
        }
    }
}

/// <summary>Counts every call, also one that fails half-way.</summary>
internal sealed class MeteredChatClient(IChatClient inner, SpendMeter meter) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        meter.RequirePrice();
        var call = LlmCall.Of(options);
        try
        {
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }
        finally
        {
            if (call.Usage is { } usage)
            {
                meter.Add(call.Run.RunId, usage);
            }
        }
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The agent core does not stream."); // it would not be counted
}

/// <summary>For work that must not call the model at all.</summary>
internal sealed class NoChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("This command never calls the model.");

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("This command never calls the model.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
