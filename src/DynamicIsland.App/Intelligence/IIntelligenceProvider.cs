using System;
using System.Threading;
using System.Threading.Tasks;

namespace DynamicIsland.App.Intelligence
{
    /// <summary>
    /// Model-independent intelligence abstraction for Buddy.
    /// Allows swapping or adding LLM providers without changing Buddy's Windows execution system.
    /// </summary>
    public interface IIntelligenceProvider
    {
        string ProviderName { get; }
        string ModelName { get; }

        Task<AssistantResponse> ChatAsync(AssistantRequest request, CancellationToken ct = default);

        Task<AssistantResponse> ChatStreamingAsync(
            AssistantRequest request,
            Action<string>? onPartialContent,
            CancellationToken ct = default) => ChatAsync(request, ct);

        Task<IntelligenceHealthResult> CheckHealthAsync(CancellationToken ct = default);
    }
}
