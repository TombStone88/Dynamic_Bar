using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Controls
{
    public partial class TimerDeck : UserControl
    {
        public event Action? CancelOrDismissRequested;

        private bool _isCompleted;
        private bool _isHovering;

        public TimerDeck()
        {
            InitializeComponent();
        }

        public void UpdateCountdown(FocusTimerSnapshot snapshot)
        {
            _isCompleted = false;
            ActionButton.Visibility = Visibility.Visible;
            ReminderLabelText.TextAlignment = TextAlignment.Left;
            CountdownText.Text = snapshot.FormattedRemaining;
            ReminderLabelText.Text = snapshot.Label;
            ProgressScale.ScaleX = snapshot.Progress;
            RefreshRowVisibility();
        }

        public void ShowCompleted(string label)
        {
            _isCompleted = true;
            ActionButton.Visibility = Visibility.Collapsed;
            ReminderLabelText.TextAlignment = TextAlignment.Center;
            ReminderLabelText.Text = string.IsNullOrWhiteSpace(label) ? "Timer done" : label;
            ProgressScale.ScaleX = 0.0;
            RefreshRowVisibility();
        }

        private void RefreshRowVisibility()
        {
            bool showDetails = _isCompleted || _isHovering;
            CountdownRow.Visibility = showDetails ? Visibility.Collapsed : Visibility.Visible;
            HoverRow.Visibility = showDetails ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnMouseEnter(object sender, MouseEventArgs e)
        {
            _isHovering = true;
            RefreshRowVisibility();
        }

        private void OnMouseLeave(object sender, MouseEventArgs e)
        {
            _isHovering = false;
            RefreshRowVisibility();
        }

        private void OnActionButtonClick(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            CancelOrDismissRequested?.Invoke();
        }
    }
}
