using System;
using System.Collections.Generic;

namespace DynamicIsland.App.Learning.Models
{
    public enum MemoryCategory
    {
        UserPreference,
        PreviousCorrection,
        SuccessfulPattern,
        FrequentTask,
        AppPreference,
        ContextualInfo
    }

    public sealed class MemoryEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public MemoryCategory Category { get; set; }
        public string Key { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public List<string> TriggerKeywords { get; set; } = new();
        public double Confidence { get; set; } = 0.6;
        public int UseCount { get; set; } = 1;
        public bool IsVerified { get; set; }
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
    }
}
