using System;
using System.Collections.Generic;

namespace DynamicIsland.App.Learning.Models
{
    public sealed class CommunicationPreferences
    {
        public string PreferredLanguage { get; set; } = "en";
        public string ResponseStyle { get; set; } = "concise";
        public bool IsExplicit { get; set; } = false;
    }

    public sealed class ExecutionBehaviorPreferences
    {
        public string? PreferredBrowser { get; set; }
        public bool PreferredBrowserIsExplicit { get; set; }
        public bool NavigateCurrentTabByDefault { get; set; } = true;
        public bool AutoAttachScreenVision { get; set; } = true;
    }

    public sealed class ConfirmationPreferences
    {
        public bool RequireConfirmationForClose { get; set; } = true;
        public bool RequireConfirmationForDestructiveUi { get; set; } = true;
    }

    public sealed class ProfileInstruction
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public string Rule { get; set; } = string.Empty;
        public bool IsExplicit { get; set; } = true;
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class FrequentAppStat
    {
        public string AppName { get; set; } = string.Empty;
        public int LaunchCount { get; set; }
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
        public bool IsExplicit { get; set; } = false;
        public double Confidence { get; set; } = 0.3;
    }

    public sealed class UserWorkflowPreference
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public bool IsExplicit { get; set; }
        public double Confidence { get; set; } = 0.5;
        public int UseCount { get; set; }
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Persistent, structured user profile separating explicit user instructions
    /// from inferred usage patterns.
    /// </summary>
    public sealed class UserProfile
    {
        public int Version { get; set; } = 1;
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

        public CommunicationPreferences Communication { get; set; } = new();
        public ExecutionBehaviorPreferences Execution { get; set; } = new();
        public ConfirmationPreferences Confirmation { get; set; } = new();

        public List<ProfileInstruction> ExplicitInstructions { get; set; } = new();
        public List<FrequentAppStat> FrequentlyUsedApps { get; set; } = new();
        public List<UserWorkflowPreference> CommonWorkflows { get; set; } = new();
    }
}
