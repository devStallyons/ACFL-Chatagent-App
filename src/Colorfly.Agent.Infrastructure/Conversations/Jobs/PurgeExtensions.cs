using Microsoft.Extensions.DependencyInjection;

namespace Colorfly.Agent.Infrastructure.Conversations.Jobs;

/// <summary>Registers the retention purge of conversations (E04 UC-CONV-06).</summary>
public static class PurgeExtensions
{
    /// <summary>Needs <c>AddConversationMemory</c> and the audit trail of <c>AddTenantRegistry</c>. For the service only.</summary>
    public static IServiceCollection AddConversationPurge(this IServiceCollection services)
    {
        services.AddSingleton<ConversationPurgeStore>();
        services.AddHostedService<ConversationPurgeJob>();
        return services;
    }
}
