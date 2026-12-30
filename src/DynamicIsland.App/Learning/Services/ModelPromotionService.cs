using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Intelligence;
using DynamicIsland.App.Intelligence.Providers;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Learning.Services
{
    /// <summary>
    /// Phase 8, Stage D: Evaluates candidate models against the current production model
    /// on held_out_eval.json, enforces configurable promotion gates, tracks model registry
    /// versions, and performs automatic/manual rollback on health failure.
    /// </summary>
    public sealed class ModelPromotionService
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private readonly SettingsService _settingsService;
        private readonly string _registryPath;
        private readonly string _heldOutPath;
        private readonly string _reportsDir;
        private readonly Func<string, IIntelligenceProvider> _providerFactory;
        private readonly object _lock = new();
        private ModelRegistryState _registry;

        public ModelPromotionService(
            SettingsService? settingsService = null,
            string? registryPath = null,
            string? heldOutPath = null,
            string? reportsDir = null,
            Func<string, IIntelligenceProvider>? providerFactory = null)
        {
            _settingsService = settingsService ?? SettingsService.Instance;
            _registryPath = registryPath ?? AppPaths.ModelRegistryFilePath;
            _heldOutPath = heldOutPath ?? AppPaths.HeldOutEvalDatasetFilePath;
            _reportsDir = reportsDir ?? AppPaths.EvaluationReportsDirectory;
            _providerFactory = providerFactory ?? (model => new OllamaProvider(_settingsService.Settings.OllamaEndpoint, model));
            _registry = LoadRegistry();
        }

        public ModelRegistryState GetRegistrySnapshot()
        {
            lock (_lock)
            {
                string json = JsonSerializer.Serialize(_registry, JsonOptions);
                return JsonSerializer.Deserialize<ModelRegistryState>(json, JsonOptions) ?? new ModelRegistryState();
            }
        }

        public async Task<ModelPromotionResult> EvaluateAndPromoteCandidateAsync(
            string candidateModelId,
            int datasetVersion,
            string trainingConfigReference,
            PromotionPolicyConfig? policy = null,
            string? baseModelId = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(candidateModelId))
            {
                return new ModelPromotionResult
                {
                    Promoted = false,
                    ActiveProductionModel = _settingsService.Settings.OllamaModel,
                    Message = "Candidate model identifier cannot be empty."
                };
            }

            string currentProd = _settingsService.Settings.OllamaModel;
            string baselineId = string.IsNullOrWhiteSpace(baseModelId) ? currentProd : baseModelId;

            // 1. Verify candidate model availability before switching
            var candidateProvider = _providerFactory(candidateModelId);
            var candidateHealth = await candidateProvider.CheckHealthAsync(ct).ConfigureAwait(false);
            if (!candidateHealth.IsReachable || !candidateHealth.IsModelAvailable)
            {
                return new ModelPromotionResult
                {
                    Promoted = false,
                    ActiveProductionModel = currentProd,
                    Message = $"Candidate model '{candidateModelId}' is unavailable: {candidateHealth.Message}"
                };
            }

            // 2. Read immutable held-out dataset
            var heldOutCases = EvaluationService.LoadHeldOutDataset(_heldOutPath);
            var cfg = policy ?? new PromotionPolicyConfig();
            if (heldOutCases.Count < cfg.MinimumEvaluationCases)
            {
                return new ModelPromotionResult
                {
                    Promoted = false,
                    ActiveProductionModel = currentProd,
                    Message = $"Insufficient held-out evaluation data ({heldOutCases.Count} cases; need at least {cfg.MinimumEvaluationCases})."
                };
            }

            // 3. Evaluate baseline and candidate on the exact same held-out cases
            var baselineProvider = _providerFactory(baselineId);
            var baselineBrain = new BuddyBrain(baselineProvider);
            var candidateBrain = new BuddyBrain(candidateProvider);

            var baselineSnap = await EvaluationService.EvaluateDetailedAsync(baselineBrain, baselineId, heldOutCases, ct).ConfigureAwait(false);
            var candidateSnap = await EvaluationService.EvaluateDetailedAsync(candidateBrain, candidateModelId, heldOutCases, ct).ConfigureAwait(false);

            var comparison = EvaluationService.CompareModels(baselineSnap, candidateSnap, cfg);
            string reportPath = EvaluationService.SaveEvaluationReport(comparison, _reportsDir);

            // 4. Record entry in registry
            var entry = new ModelRegistryEntry
            {
                ModelVersion = $"v{datasetVersion}",
                ModelIdentifier = candidateModelId,
                BaseModelIdentifier = baselineId,
                DatasetVersion = datasetVersion,
                TrainingConfigReference = trainingConfigReference,
                PromotionStatus = comparison.MeetsPromotionGate ? "Promoted" : "Rejected",
                CreatedUtc = DateTime.UtcNow,
                EvaluationReportPath = reportPath,
                ComparisonReport = comparison
            };

            if (!comparison.MeetsPromotionGate)
            {
                lock (_lock)
                {
                    _registry.Entries.Add(entry);
                    SaveRegistryLocked();
                }

                return new ModelPromotionResult
                {
                    Promoted = false,
                    ActiveProductionModel = currentProd,
                    Message = comparison.Recommendation,
                    Comparison = comparison
                };
            }

            // 5. Safe promotion: save previous model, switch, and verify post-switch health
            lock (_lock)
            {
                _registry.PreviousProductionModel = currentProd;
                _registry.ProductionModel = candidateModelId;
                _registry.Entries.Add(entry);
                SaveRegistryLocked();
            }

            _settingsService.Settings.OllamaModel = candidateModelId;
            _settingsService.Save();

            var postSwitchHealth = await candidateProvider.CheckHealthAsync(ct).ConfigureAwait(false);
            if (!postSwitchHealth.IsReachable || !postSwitchHealth.IsModelAvailable)
            {
                // Automatic rollback if post-switch health check fails
                _settingsService.Settings.OllamaModel = currentProd;
                _settingsService.Save();

                lock (_lock)
                {
                    entry.PromotionStatus = "RolledBack";
                    _registry.ProductionModel = currentProd;
                    _registry.RollbackHistory.Add(new ModelRollbackRecord
                    {
                        FromModel = candidateModelId,
                        ToModel = currentProd,
                        Reason = $"Post-promotion health check failed: {postSwitchHealth.Message}",
                        Automatic = true
                    });
                    SaveRegistryLocked();
                }

                return new ModelPromotionResult
                {
                    Promoted = false,
                    RolledBack = true,
                    ActiveProductionModel = currentProd,
                    Message = $"Automatic rollback to '{currentProd}' after post-switch health check failed.",
                    Comparison = comparison
                };
            }

            return new ModelPromotionResult
            {
                Promoted = true,
                ActiveProductionModel = candidateModelId,
                Message = comparison.Recommendation,
                Comparison = comparison
            };
        }

        public ModelPromotionResult ManualRollback(string reason = "Manual rollback requested.")
        {
            string current = _settingsService.Settings.OllamaModel;
            string target;

            lock (_lock)
            {
                target = !string.IsNullOrWhiteSpace(_registry.PreviousProductionModel)
                    ? _registry.PreviousProductionModel!
                    : "qwen3.5:4b";

                _registry.ProductionModel = target;
                _registry.RollbackHistory.Add(new ModelRollbackRecord
                {
                    FromModel = current,
                    ToModel = target,
                    Reason = reason,
                    Automatic = false
                });
                SaveRegistryLocked();
            }

            _settingsService.Settings.OllamaModel = target;
            _settingsService.Save();

            return new ModelPromotionResult
            {
                Promoted = false,
                RolledBack = true,
                ActiveProductionModel = target,
                Message = $"Manually rolled back from '{current}' to '{target}'."
            };
        }

        private ModelRegistryState LoadRegistry()
        {
            try
            {
                if (File.Exists(_registryPath))
                {
                    var loaded = JsonSerializer.Deserialize<ModelRegistryState>(File.ReadAllText(_registryPath), JsonOptions);
                    if (loaded != null) return loaded;
                }
            }
            catch { }

            return new ModelRegistryState
            {
                ProductionModel = _settingsService.Settings.OllamaModel
            };
        }

        private void SaveRegistryLocked()
        {
            try
            {
                string? dir = Path.GetDirectoryName(_registryPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllText(_registryPath, JsonSerializer.Serialize(_registry, JsonOptions));
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("ModelPromotionService", $"Failed to save model registry: {ex.Message}");
            }
        }
    }
}
