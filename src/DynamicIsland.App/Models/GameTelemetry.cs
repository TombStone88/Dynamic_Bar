using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace DynamicIsland.App.Models
{
    /// <summary>
    /// Holds game telemetry information: process name, FPS, GPU temp, CPU usage.
    /// </summary>
    public class GameTelemetry : INotifyPropertyChanged
    {
        private string _gameName = string.Empty;
        private int _fps;
        private float _gpuTemp;
        private float _cpuUsage;
        private bool _isGameActive;

        public string GameName
        {
            get => _gameName;
            set { _gameName = value; OnPropertyChanged(); }
        }

        public int Fps
        {
            get => _fps;
            set { _fps = value; OnPropertyChanged(); }
        }

        public float GpuTemp
        {
            get => _gpuTemp;
            set { _gpuTemp = value; OnPropertyChanged(); }
        }

        public float CpuUsage
        {
            get => _cpuUsage;
            set { _cpuUsage = value; OnPropertyChanged(); }
        }

        public bool IsGameActive
        {
            get => _isGameActive;
            set { _isGameActive = value; OnPropertyChanged(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
