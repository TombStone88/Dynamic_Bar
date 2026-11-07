using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace DynamicIsland.App.Converters
{
    /// <summary>
    /// Converts a boolean to Visibility (true = Visible, false = Collapsed).
    /// </summary>
    public class BoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool invert = parameter is string s && s.Equals("Invert", StringComparison.OrdinalIgnoreCase);
            bool boolValue = value is bool b && b;
            if (invert) boolValue = !boolValue;
            return boolValue ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotImplementedException();
    }

    /// <summary>
    /// Converts a TimeSpan to a formatted string like "1:23" or "-3:26".
    /// </summary>
    public class TimeSpanToStringConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is TimeSpan ts)
            {
                bool showNegative = parameter is string s && s == "Remaining";
                if (showNegative)
                {
                    return $"-{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
                }
                return $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
            }
            return "0:00";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotImplementedException();
    }

    /// <summary>
    /// Converts a double (progress 0-1) to a width value based on the container width.
    /// </summary>
    public class ProgressToWidthConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values.Length >= 2 && values[0] is double progress && values[1] is double maxWidth)
            {
                return progress * maxWidth;
            }
            return 0.0;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
            => throw new NotImplementedException();
    }

    /// <summary>
    /// Converts FPS value to a color (emerald for ≥45, amber for less).
    /// </summary>
    public class FpsToColorConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is int fps)
            {
                return fps >= 45 ? "#10B981" : "#F59E0B";
            }
            return "#10B981";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotImplementedException();
    }
}
