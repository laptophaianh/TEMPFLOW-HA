using LibreHardwareMonitor.Hardware;
using TempflowHud.Models;
using System.Runtime.InteropServices;

namespace TempflowHud.Services;

public sealed class HardwareMonitor : IDisposable
{
    private readonly Computer computer = new()
    {
        IsCpuEnabled = true, IsGpuEnabled = true, IsStorageEnabled = true,
        IsMotherboardEnabled = true, IsControllerEnabled = true
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX buffer);

    private bool isOpen;
    public string? InitializationWarning { get; private set; }

    // A missing/unsupported sensor driver must never prevent the HUD window from opening.
    public HardwareMonitor()
    {
        try { computer.Open(); isOpen = true; }
        catch (Exception ex)
        {
            InitializationWarning = ex.GetType().Name + ": " + ex.Message;
            try { computer.Close(); } catch { }
        }
    }

    public IReadOnlyList<SensorReading> Read()
    {
        if (!isOpen) return UnavailableRows();
        var all = new List<(IHardware hw, ISensor sensor)>();
        foreach (var hardware in computer.Hardware)
        {
            try { hardware.Update(); Collect(hardware, all); }
            catch (Exception ex) { InitializationWarning ??= ex.GetType().Name + ": " + ex.Message; }
        }

        var cpuTemp = Find(all, HardwareType.Cpu, SensorType.Temperature, "CPU Package", "Core (Tctl/Tdie)", "Core Max");
        var cpuLoad = Find(all, HardwareType.Cpu, SensorType.Load, "CPU Total", "Total");
        var cpuClock = Find(all, HardwareType.Cpu, SensorType.Clock, "CPU Core #1", "Core Average");
        var cpuPower = Find(all, HardwareType.Cpu, SensorType.Power, "CPU Package", "Package");
        var gpuTypes = new[] { HardwareType.GpuAmd, HardwareType.GpuNvidia, HardwareType.GpuIntel };
        var gpuTemp = FindAny(all, gpuTypes, SensorType.Temperature, "GPU Core", "GPU Temperature", "Core");
        var gpuHot = FindAny(all, gpuTypes, SensorType.Temperature, "Hot Spot", "Hotspot");
        var gpuLoad = FindAny(all, gpuTypes, SensorType.Load, "GPU Core", "GPU");
        var gpuClock = FindAny(all, gpuTypes, SensorType.Clock, "GPU Core", "Core");
        var gpuPower = FindAny(all, gpuTypes, SensorType.Power, "GPU Package", "GPU");
        var vram = FindAny(all, gpuTypes, SensorType.SmallData, "GPU Memory Used", "Memory Used") ??
                   FindAny(all, gpuTypes, SensorType.Data, "GPU Memory Used", "Memory Used");
        var ssdTemp = all.FirstOrDefault(x => x.hw.HardwareType == HardwareType.Storage && x.sensor.SensorType == SensorType.Temperature);
        var ssdRead = all.FirstOrDefault(x => x.hw.HardwareType == HardwareType.Storage && x.sensor.SensorType == SensorType.Throughput && x.sensor.Name.Contains("Read", StringComparison.OrdinalIgnoreCase));
        var ssdWrite = all.FirstOrDefault(x => x.hw.HardwareType == HardwareType.Storage && x.sensor.SensorType == SensorType.Throughput && x.sensor.Name.Contains("Write", StringComparison.OrdinalIgnoreCase));
        var fan = all.FirstOrDefault(x => x.sensor.SensorType == SensorType.Fan);
        var vrm = Find(all, HardwareType.Motherboard, SensorType.Temperature, "VRM", "MOS");
        var rows = new List<SensorReading>
        {
            Make("CPU Temp", cpuTemp, "Processor temperature", "#36DDFB"),
            Make("CPU Load", cpuLoad, "Total utilization", "#61E7C2"),
            Make("CPU Clock", cpuClock, "Core frequency", "#8EDBFF"),
            Make("CPU Power", cpuPower, "Package power", "#FFC16B"),
            Make("GPU Temp", gpuTemp, gpuHot.HasValue ? "Hotspot " + Format(gpuHot.Value.sensor) : "Core temperature", "#FFB15D"),
            Make("GPU Load", gpuLoad, "Graphics utilization", "#FF8F75"),
            Make("GPU Clock", gpuClock, "Core frequency", "#FFD17C"),
            Make("GPU Power", gpuPower, "Board power", "#FFA66E"),
            Make("VRAM", vram, "Video memory used", "#C99BFF"),
            new SensorReading("RAM", GetRamUsage(), "System memory in use", "#C99BFF"),
            Make("SSD Temp", ssdTemp.sensor == null ? null : ssdTemp, "Drive temperature", "#6ADCFB"),
            Make("SSD Read", ssdRead.sensor == null ? null : ssdRead, "Read throughput", "#7CE4D0"),
            Make("SSD Write", ssdWrite.sensor == null ? null : ssdWrite, "Write throughput", "#7CE4D0"),
            Make("FAN", fan.sensor == null ? null : fan, "Fan speed", "#67E4D0"),
            Make("VRM", vrm, "Motherboard sensor", "#FFB66B")
        };
        return rows;
    }

    private static string GetRamUsage()
    {
        var memory = new MEMORYSTATUSEX();
        return GlobalMemoryStatusEx(memory) ? $"{memory.dwMemoryLoad}%" : "N/A";
    }

    private static void Collect(IHardware hardware, List<(IHardware hw, ISensor sensor)> values)
    {
        foreach (var sensor in hardware.Sensors) values.Add((hardware, sensor));
        foreach (var sub in hardware.SubHardware) { sub.Update(); Collect(sub, values); }
    }

    private static (IHardware hw, ISensor sensor)? Find(List<(IHardware hw, ISensor sensor)> all, HardwareType type, SensorType sensorType, params string[] names) =>
        all.FirstOrDefault(x => x.hw.HardwareType == type && x.sensor.SensorType == sensorType && names.Any(n => x.sensor.Name.Contains(n, StringComparison.OrdinalIgnoreCase))) is var found && found.sensor != null ? found : null;

    private static (IHardware hw, ISensor sensor)? FindAny(List<(IHardware hw, ISensor sensor)> all, HardwareType[] types, SensorType sensorType, params string[] names) =>
        all.FirstOrDefault(x => types.Contains(x.hw.HardwareType) && x.sensor.SensorType == sensorType && names.Any(n => x.sensor.Name.Contains(n, StringComparison.OrdinalIgnoreCase))) is var found && found.sensor != null ? found : null;

    private static SensorReading Make(string name, (IHardware hw, ISensor sensor)? item, string detail, string accent) =>
        item == null || item.Value.sensor.Value == null
            ? new(name, "N/A", detail, accent, false)
            : new(name, Format(item.Value.sensor), detail, accent);

    private static string Format(ISensor sensor)
    {
        if (sensor.Value == null) return "N/A";
        var unit = sensor.SensorType switch
        {
            SensorType.Temperature => "°C",
            SensorType.Load => "%",
            SensorType.Clock => " MHz",
            SensorType.Power => " W",
            SensorType.Fan => " RPM",
            SensorType.Data => " GB",
            SensorType.SmallData => " MB",
            SensorType.Throughput => " MB/s",
            _ => ""
        };
        var value = sensor.Value.Value;
        return $"{value:0.#}{unit}";
    }

    private static IReadOnlyList<SensorReading> UnavailableRows() => new SensorReading[]
    {
        new("CPU Temp", "N/A", "Sensor unavailable", "#36DDFB", false),
        new("CPU Load", "N/A", "Sensor unavailable", "#61E7C2", false),
        new("CPU Clock", "N/A", "Sensor unavailable", "#8EDBFF", false),
        new("CPU Power", "N/A", "Sensor unavailable", "#FFC16B", false),
        new("GPU Temp", "N/A", "Sensor unavailable", "#FFB15D", false),
        new("GPU Load", "N/A", "Sensor unavailable", "#FF8F75", false),
        new("GPU Clock", "N/A", "Sensor unavailable", "#FFD17C", false),
        new("GPU Power", "N/A", "Sensor unavailable", "#FFA66E", false),
        new("VRAM", "N/A", "Sensor unavailable", "#C99BFF", false),
        new("RAM", "N/A", "System memory unavailable", "#C99BFF", false),
        new("SSD Temp", "N/A", "Sensor unavailable", "#6ADCFB", false),
        new("SSD Read", "N/A", "Sensor unavailable", "#7CE4D0", false),
        new("SSD Write", "N/A", "Sensor unavailable", "#7CE4D0", false),
        new("FAN", "N/A", "Sensor unavailable", "#67E4D0", false),
        new("VRM", "N/A", "Sensor unavailable", "#FFB66B", false)
    };

    public void Dispose() { try { if (isOpen) computer.Close(); } catch { } isOpen = false; }
}