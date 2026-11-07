using System;
using NAudio.Wave;

class Program
{
    static void Main()
    {
        Console.WriteLine($"WaveIn device count: {WaveInEvent.DeviceCount}");
        for (int i = -1; i < WaveInEvent.DeviceCount; i++)
        {
            try
            {
                var caps = WaveInEvent.GetCapabilities(i);
                Console.WriteLine($"Device {i}: '{caps.ProductName}' (Channels: {caps.Channels})");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Device {i}: Error - {ex.Message}");
            }
        }
    }
}
