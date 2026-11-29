// 由 大龙虾 于 2026-09-04 创建，用于 HardwareTaskbar 第二阶段：唯一数据门面 SensorService
// 规则 8：UI/ViewModel 永远只接收 HardwareState，不允许调用任何硬件 API。
// 本类对外只暴露一个方法：GetCurrentState()
using System.Diagnostics;
using LibreHardwareMonitor.Hardware;
using HardwareTaskbar.Models;

namespace HardwareTaskbar.Services;

/// <summary>
/// 硬件数据统一门面（全局单例）。
/// 内部持有全部读取器（GPU/CPU/网络/LHM），一次性读取聚合为 HardwareState。
/// 规则 6/7：NVML 与 LHM Computer 各自只初始化一次，全局复用。
/// </summary>
public sealed class SensorService : IDisposable
{
    private static readonly Lazy<SensorService> _instance = new(() => new SensorService());

    /// <summary>全局唯一实例。</summary>
    public static SensorService Instance => _instance.Value;

    private readonly GpuMonitor _gpu = GpuMonitor.Instance;
    private readonly CpuMonitor _cpuUsage = new CpuMonitor();
    private readonly Computer _computer;
    private readonly IHardware? _cpu;
    private readonly ISensor? _packageTempSensor;
    private readonly NetworkMonitor _network = new();
    private readonly IHardware? _memory;
    // 物理内存传感器（2026-11-29 修正）：必须按 Index 精确选中 TotalMemory 的 idx0/idx1；
    // 同名 "Memory Used" 在 VirtualMemory（已提交 165/236，含页文件）上还有 idx2，
    // 老版按名 FirstOrDefault 正好抓错到虚拟内存（老大 11-29 实测 165/236 根因）。
    private readonly ISensor? _memoryUsedSensor;   // "Memory Used" idx0（GiB，物理已用）
    private readonly ISensor? _memoryAvailSensor;  // "Memory Available" idx1（GiB，物理可用）
    private readonly object _gate = new();

    private SensorService()
    {
        // LHM：Computer 只创建一次（规则 7）。开 CPU（温度）+ Memory（内存占用，2026-11-29 老大要求新增），其余控制器全关，启动快。
        _computer = new Computer { IsCpuEnabled = true, IsMemoryEnabled = true };
        _computer.Open();

        foreach (var hw in _computer.Hardware)
        {
            if (hw.HardwareType == HardwareType.Cpu)
            {
                _cpu = hw;
                _packageTempSensor = hw.Sensors
                    .FirstOrDefault(s =>
                        s.SensorType == SensorType.Temperature &&
                        s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase));
                break;
            }
        }

        // 内存控制器（2026-11-29 新增，同日修正）：只认 TotalMemory 的 idx0/idx1（物理），
        // 不碰虚拟内存（已提交）那对同名传感器；遍历完不提前 break，防 VirtualMemory 在前时抓错。
        foreach (var hw in _computer.Hardware)
        {
            if (hw.HardwareType != HardwareType.Memory) continue;
            foreach (var s in hw.Sensors)
            {
                if (s.SensorType != SensorType.Data) continue;
                if (_memory is null && s.Index == 0 && s.Name == "Memory Used") _memory = hw;
                if (_memoryUsedSensor is null && s.Index == 0 && s.Name == "Memory Used") _memoryUsedSensor = s;
                else if (_memoryAvailSensor is null && s.Index == 1 && s.Name.Contains("Available", StringComparison.OrdinalIgnoreCase)) _memoryAvailSensor = s;
            }
        }

        // 预热：PerformanceCounter 与网络差值首轮需要一个基准
        _cpuUsage.Read();
        _network.Read();
    }

    /// <summary>
    /// 一次性读取全部传感器，返回完整 HardwareState 快照。
    /// GPU 失败 → Gpus 为空列表；CPU 占用/温度失败 → 对应字段 null（禁止 0℃，规则 5）。
    /// </summary>
    public HardwareState GetCurrentState()
    {
        var gpus = _gpu.ReadAll();

        double? cpuUsage = _cpuUsage.Read() is { } u ? (double?)u : null;
        double? cpuTemp = ReadCpuPackageTemperature();
        (double? memUsed, double? memTotal) = ReadMemory();

        var (down, up, _) = _network.Read();

        return new HardwareState
        {
            CpuUsage = cpuUsage,
            CpuTemperature = cpuTemp,
            MemoryUsedGb = memUsed,
            MemoryTotalGb = memTotal,
            DownloadSpeed = down,
            UploadSpeed = up,
            Gpus = gpus,
            Timestamp = DateTime.Now
        };
    }

    private double? ReadCpuPackageTemperature()
    {
        lock (_gate)
        {
            if (_cpu == null || _packageTempSensor == null)
                return null;

            _cpu.Update();
            var value = _packageTempSensor.Value;
            // 合理性范围检查：超出即视为无效，返回 null（规则 5：禁止显示 0℃）
            return value is > 0 and < 125 ? (double?)value : null;
        }
    }

    /// <summary>读物理内存：Used=idx0，Total=idx0+idx1（与任务管理器"使用中/总量"同口径）；失败 → (null,null)。</summary>
    private (double? Used, double? Total) ReadMemory()
    {
        lock (_gate)
        {
            if (_memory is null || _memoryUsedSensor is null || _memoryAvailSensor is null)
                return (null, null);
            _memory.Update();
            double? used = _memoryUsedSensor.Value is > 0 and var u ? (double?)u : null;
            double? avail = _memoryAvailSensor.Value is > 0 and var a ? (double?)a : null;
            return (used, used is not null && avail is not null ? used + avail : null);
        }
    }

    public void Dispose()
    {
        _cpuUsage.Dispose();
        _computer.Close();
    }
}
