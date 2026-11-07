using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DynamicIsland.App.Controls
{
    public partial class CalendarDeck : UserControl
    {
        private static readonly SolidColorBrush NormalDayBrush = CreateFrozen(Color.FromRgb(0xE2, 0xE8, 0xF0));
        private static readonly SolidColorBrush WeekendDayBrush = CreateFrozen(Color.FromRgb(0xEF, 0x44, 0x44));
        private static readonly SolidColorBrush TodayBadgeBrush = CreateFrozen(Color.FromRgb(0xD8, 0x58, 0x43));

        public event Action<int>? PageRequested;

        private static SolidColorBrush CreateFrozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        public CalendarDeck()
        {
            InitializeComponent();
            PopulateCalendar();
        }

        public void PopulateCalendar()
        {
            var now = DateTime.Now;

            // Update Left Inset Card
            MonthText.Text = now.ToString("MMMM", CultureInfo.InvariantCulture).ToUpperInvariant();
            YearText.Text = now.Year.ToString();
            DayNumberText.Text = now.Day.ToString();
            DayOfWeekText.Text = now.ToString("dddd", CultureInfo.InvariantCulture);

            // Populate Grid
            DaysGrid.Children.Clear();

            var firstDayOfMonth = new DateTime(now.Year, now.Month, 1);
            int startingDayOfWeek = (int)firstDayOfMonth.DayOfWeek; // 0 = Sunday
            int daysInMonth = DateTime.DaysInMonth(now.Year, now.Month);

            // Empty cells before start of month
            for (int i = 0; i < startingDayOfWeek; i++)
            {
                DaysGrid.Children.Add(new Grid());
            }

            for (int day = 1; day <= daysInMonth; day++)
            {
                var cellGrid = new Grid
                {
                    Width = 24,
                    Height = 20,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };

                bool isToday = (day == now.Day);
                var cellDate = new DateTime(now.Year, now.Month, day);
                bool isWeekend = cellDate.DayOfWeek == DayOfWeek.Sunday || cellDate.DayOfWeek == DayOfWeek.Saturday;

                if (isToday)
                {
                    // Active terracotta circle
                    var badge = new Ellipse
                    {
                        Width = 20,
                        Height = 20,
                        Fill = TodayBadgeBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    cellGrid.Children.Add(badge);
                }

                var text = new TextBlock
                {
                    Text = day.ToString(),
                    FontSize = 10.5,
                    FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI, sans-serif"),
                    FontWeight = isToday ? FontWeights.Bold : FontWeights.SemiBold,
                    Foreground = isToday ? Brushes.White : (isWeekend ? WeekendDayBrush : NormalDayBrush),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };

                cellGrid.Children.Add(text);
                DaysGrid.Children.Add(cellGrid);
            }

            // Fill remaining cells up to 42 (6 rows x 7 cols) to keep alignment uniform
            int totalCells = startingDayOfWeek + daysInMonth;
            for (int i = totalCells; i < 42; i++)
            {
                DaysGrid.Children.Add(new Grid());
            }
        }

        private void OnDotCalendarClick(object sender, MouseButtonEventArgs e)
        {
            PageRequested?.Invoke(0);
        }

        private void OnDotMusicClick(object sender, MouseButtonEventArgs e)
        {
            PageRequested?.Invoke(1);
        }
    }
}
