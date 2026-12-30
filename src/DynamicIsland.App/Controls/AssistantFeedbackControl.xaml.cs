using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Learning.Services;

namespace DynamicIsland.App.Controls
{
    public sealed record FeedbackSubmissionRequest(
        string OriginalInstruction,
        string InterpretedSummary,
        string SelectedTool,
        string SelectedArguments,
        string ExecutionResult,
        bool Succeeded,
        string UserCorrection
    );

    public sealed record FeedbackSubmissionResult(
        bool Submitted,
        InteractionFeedbackRecord? Record,
        bool EligibleForTrainingDataset,
        string StatusMessage
    );

    /// <summary>
    /// Independent, reusable inline correction control for LARA assistant responses.
    /// Connects to existing Phase 8 feedback and dataset services without tight host coupling.
    /// </summary>
    public partial class AssistantFeedbackControl : UserControl
    {
        public static readonly DependencyProperty IsFeedbackEnabledProperty =
            DependencyProperty.Register(
                nameof(IsFeedbackEnabled),
                typeof(bool),
                typeof(AssistantFeedbackControl),
                new PropertyMetadata(true, OnIsFeedbackEnabledChanged));

        public bool IsFeedbackEnabled
        {
            get => (bool)GetValue(IsFeedbackEnabledProperty);
            set => SetValue(IsFeedbackEnabledProperty, value);
        }

        public bool IsEditingCorrection => InputRow.Visibility == Visibility.Visible;

        public event Action<bool>? EditingStateChanged;
        public event Action<InteractionFeedbackRecord>? FeedbackSubmitted;

        private string _originalInstruction = string.Empty;
        private string _interpretedSummary = string.Empty;
        private string _selectedTool = string.Empty;
        private string _selectedArgs = "{}";
        private string _executionResult = string.Empty;
        private bool _succeeded = true;

        public AssistantFeedbackControl()
        {
            InitializeComponent();
            CorrectionTextBox.TextChanged += (_, _) =>
                PlaceholderText.Visibility = string.IsNullOrEmpty(CorrectionTextBox.Text)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
        }

        private static void OnIsFeedbackEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AssistantFeedbackControl ctrl && e.NewValue is bool enabled && !enabled)
            {
                ctrl.ClearContext();
            }
        }

        public void SetInteractionContext(
            string originalInstruction,
            string interpretedSummary,
            string? selectedTool = null,
            string? selectedArgs = null,
            string? executionResult = null,
            bool succeeded = true)
        {
            if (!IsFeedbackEnabled || string.IsNullOrWhiteSpace(originalInstruction))
            {
                ClearContext();
                return;
            }

            _originalInstruction = originalInstruction.Trim();
            _interpretedSummary = interpretedSummary?.Trim() ?? string.Empty;
            _selectedTool = selectedTool?.Trim() ?? string.Empty;
            _selectedArgs = string.IsNullOrWhiteSpace(selectedArgs) ? "{}" : selectedArgs.Trim();
            _executionResult = executionResult?.Trim() ?? string.Empty;
            _succeeded = succeeded;

            TriggerRow.Visibility = Visibility.Visible;
            InputRow.Visibility = Visibility.Collapsed;
            ConfirmationText.Visibility = Visibility.Collapsed;
            CorrectionTextBox.Text = string.Empty;
            Visibility = Visibility.Visible;
            EditingStateChanged?.Invoke(false);
        }

        public void ClearContext()
        {
            _originalInstruction = string.Empty;
            _interpretedSummary = string.Empty;
            _selectedTool = string.Empty;
            _selectedArgs = "{}";
            _executionResult = string.Empty;
            InputRow.Visibility = Visibility.Collapsed;
            ConfirmationText.Visibility = Visibility.Collapsed;
            Visibility = Visibility.Collapsed;
            EditingStateChanged?.Invoke(false);
        }

        public static FeedbackSubmissionResult SubmitCorrection(
            FeedbackSubmissionRequest request,
            FeedbackLearningService? feedbackService = null,
            AsrCorrectionService? asrCorrectionService = null)
        {
            if (request == null ||
                string.IsNullOrWhiteSpace(request.OriginalInstruction) ||
                string.IsNullOrWhiteSpace(request.UserCorrection))
            {
                return new FeedbackSubmissionResult(false, null, false, "Correction cannot be empty.");
            }

            var svc = feedbackService ?? FeedbackLearningService.Instance;
            var asrSvc = asrCorrectionService ?? AsrCorrectionService.Instance;
            string tool = string.IsNullOrWhiteSpace(request.SelectedTool) ? "unknown" : request.SelectedTool;
            string args = string.IsNullOrWhiteSpace(request.SelectedArguments) ? "{}" : request.SelectedArguments;
            var interp = FeedbackLearningService.InterpretFreeTextCorrection(
                request.OriginalInstruction,
                tool,
                args,
                request.UserCorrection.Trim());

            if (interp.Kind == FeedbackLearningService.CorrectionInterpretationKind.CorrectedText ||
                interp.Kind == FeedbackLearningService.CorrectionInterpretationKind.CorrectedIntent)
            {
                asrSvc.TryRegisterFromUiCorrection(request.OriginalInstruction, request.UserCorrection.Trim(), out _);
            }

            var failureKind = interp.Kind == FeedbackLearningService.CorrectionInterpretationKind.CorrectedText
                ? FailureCategory.IntentInterpretationError
                : (interp.IsVerified ? FailureCategory.ToolSelectionError : FailureCategory.IntentInterpretationError);

            var record = svc.RecordExplicitCorrection(
                originalInstruction: request.OriginalInstruction,
                selectedTool: tool,
                selectedArguments: args,
                executionResult: string.IsNullOrWhiteSpace(request.ExecutionResult) ? request.InterpretedSummary : request.ExecutionResult,
                userCorrection: request.UserCorrection.Trim(),
                expectedBehavior: request.UserCorrection.Trim(),
                failureKind: failureKind,
                expectedTool: interp.ExpectedTool,
                expectedArguments: interp.ExpectedArguments,
                isVerified: interp.IsVerified);

            bool datasetEligible = TrainingDatasetCuratorService.TryConvertToTrainingExample(record, out _, out _);
            return new FeedbackSubmissionResult(true, record, datasetEligible, "✓ Correction saved");
        }

        public void FocusInput()
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                CorrectionTextBox.Focus();
                Keyboard.Focus(CorrectionTextBox);
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        private void OnCorrectButtonClick(object sender, RoutedEventArgs e)
        {
            if (!IsFeedbackEnabled) return;
            TriggerRow.Visibility = Visibility.Collapsed;
            ConfirmationText.Visibility = Visibility.Collapsed;
            InputRow.Visibility = Visibility.Visible;
            EditingStateChanged?.Invoke(true);
            FocusInput();
        }

        private void OnCancelButtonClick(object sender, RoutedEventArgs e)
        {
            InputRow.Visibility = Visibility.Collapsed;
            TriggerRow.Visibility = Visibility.Visible;
            EditingStateChanged?.Invoke(false);
        }

        private void OnCorrectionTextBoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                ExecuteSubmit();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                OnCancelButtonClick(sender, e);
            }
        }

        private void OnSubmitButtonClick(object sender, RoutedEventArgs e)
        {
            ExecuteSubmit();
        }

        private void ExecuteSubmit()
        {
            if (!IsFeedbackEnabled) return;

            var result = SubmitCorrection(new FeedbackSubmissionRequest(
                _originalInstruction,
                _interpretedSummary,
                _selectedTool,
                _selectedArgs,
                _executionResult,
                _succeeded,
                CorrectionTextBox.Text));

            if (!result.Submitted || result.Record == null)
            {
                return;
            }

            InputRow.Visibility = Visibility.Collapsed;
            TriggerRow.Visibility = Visibility.Collapsed;
            ConfirmationText.Text = result.StatusMessage;
            ConfirmationText.Visibility = Visibility.Visible;
            EditingStateChanged?.Invoke(false);
            FeedbackSubmitted?.Invoke(result.Record);
        }
    }
}
