// Starlit Observatory - live hardware sensors (GPU temp, clocks, power, fan, voltage; CPU temp & power).
// Reads NVIDIA GPU telemetry directly via NVML (nvml.dll) and NVAPI (nvapi64.dll) with no admin rights,
// and enriches CPU temperature/power (and non-NVIDIA GPUs) from MSI Afterburner (MAHMSharedMemory),
// HWiNFO64 (Global\HWiNFO_SENS_SM2), or Windows ACPI thermal zones when available.
using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using LibreHardwareMonitor.Hardware;

namespace Observatory
{
    sealed class DirectCpuReader : IDisposable
    {
        Computer computer;
        bool ready;

        public DirectCpuReader()
        {
            try
            {
                computer = new Computer { IsCpuEnabled = true };
                computer.Open();
                ready = true;
            }
            catch
            {
                CloseQuietly();
            }
        }

        public void Fill(Reading r)
        {
            if (!ready || computer == null) return;
            try
            {
                foreach (IHardware hw in computer.Hardware)
                {
                    if (hw.HardwareType != HardwareType.Cpu) continue;
                    hw.Update();
                    double tempFallback = double.NaN, powerFallback = double.NaN, clockMax = double.NaN;
                    foreach (ISensor s in hw.Sensors)
                    {
                        if (!s.Value.HasValue) continue;
                        double v = s.Value.Value;
                        if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                        string n = s.Name ?? "";
                        if (s.SensorType == SensorType.Temperature && v > 0 && v < 130)
                        {
                            if (n.IndexOf("Tctl", StringComparison.OrdinalIgnoreCase) >= 0
                                || n.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0)
                                r.CpuTemp = v;
                            else if (double.IsNaN(tempFallback) && n.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0)
                                tempFallback = v;
                        }
                        else if (s.SensorType == SensorType.Power && v >= 0 && v < 600)
                        {
                            if (n.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0)
                                r.CpuPowerW = v;
                            else if (double.IsNaN(powerFallback) && n.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0)
                                powerFallback = v;
                        }
                        else if (s.SensorType == SensorType.Clock && v > 200 && v < 10000)
                        {
                            if (n.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0 && (double.IsNaN(clockMax) || v > clockMax))
                                clockMax = v;
                        }
                    }
                    if (double.IsNaN(r.CpuTemp) && !double.IsNaN(tempFallback)) r.CpuTemp = tempFallback;
                    if (double.IsNaN(r.CpuPowerW) && !double.IsNaN(powerFallback)) r.CpuPowerW = powerFallback;
                    if (!double.IsNaN(clockMax)) r.CpuGHz = clockMax / 1000.0;
                }
            }
            catch { }
        }

        void CloseQuietly()
        {
            ready = false;
            if (computer != null) { try { computer.Close(); } catch { } computer = null; }
        }

        public void Dispose() { CloseQuietly(); }
    }

    public class Sensors : IDisposable
    {
        // ---- NVML (nvml.dll)
        [DllImport("nvml.dll")] static extern int nvmlInit_v2();
        [DllImport("nvml.dll")] static extern int nvmlShutdown();
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetClockInfo(IntPtr device, int clockType, out uint clockMHz);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMilliwatts);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint speedPercent);

        // ---- NVAPI (nvapi64.dll) for GPU core voltage
        [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface")]
        static extern IntPtr NvApiQuery(uint id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvInitFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvEnumFn(IntPtr[] handles, out int count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvVoltFn(IntPtr gpu, IntPtr buf);

        bool nvmlReady;
        IntPtr nvmlDev;

        bool nvapiReady;
        IntPtr nvapiGpu;
        NvVoltFn nvapiVolt;
        IntPtr nvapiBuf;
        DirectCpuReader cpuReader;

        public Sensors()
        {
            InitNvml();
            InitNvapi();
            try { cpuReader = new DirectCpuReader(); } catch { }
        }

        void InitNvml()
        {
            try
            {
                if (nvmlInit_v2() == 0)
                {
                    if (nvmlDeviceGetHandleByIndex_v2(0, out nvmlDev) == 0 && nvmlDev != IntPtr.Zero)
                        nvmlReady = true;
                    else
                        nvmlShutdown();
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch (BadImageFormatException) { }
        }

        void InitNvapi()
        {
            try
            {
                IntPtr pInit = NvApiQuery(0x0150E828);
                IntPtr pEnum = NvApiQuery(0xE5AC921F);
                IntPtr pVolt = NvApiQuery(0x465F9BCF); // NvAPI_GPU_ClientVoltRailsGetStatus
                if (pInit == IntPtr.Zero || pEnum == IntPtr.Zero || pVolt == IntPtr.Zero) return;
                NvInitFn init = (NvInitFn)Marshal.GetDelegateForFunctionPointer(pInit, typeof(NvInitFn));
                if (init() != 0) return;
                NvEnumFn enumGpus = (NvEnumFn)Marshal.GetDelegateForFunctionPointer(pEnum, typeof(NvEnumFn));
                IntPtr[] handles = new IntPtr[64];
                int count;
                if (enumGpus(handles, out count) != 0 || count <= 0 || handles[0] == IntPtr.Zero) return;
                nvapiGpu = handles[0];
                nvapiVolt = (NvVoltFn)Marshal.GetDelegateForFunctionPointer(pVolt, typeof(NvVoltFn));
                nvapiBuf = Marshal.AllocHGlobal(128);
                nvapiReady = true;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch (BadImageFormatException) { }
        }

        public void Fill(Reading r)
        {
            ReadNvml(r);
            ReadNvapiVoltage(r);
            if (cpuReader != null) cpuReader.Fill(r);
            if (double.IsNaN(r.CpuTemp) || double.IsNaN(r.CpuPowerW) || double.IsNaN(r.GpuTemp) || double.IsNaN(r.GpuVoltageV))
                ReadAfterburner(r);
            if (double.IsNaN(r.CpuTemp) || double.IsNaN(r.CpuPowerW) || double.IsNaN(r.GpuVoltageV))
                ReadHwInfo(r);
        }

        void ReadNvml(Reading r)
        {
            if (!nvmlReady || nvmlDev == IntPtr.Zero) return;
            try
            {
                uint v;
                if (nvmlDeviceGetTemperature(nvmlDev, 0, out v) == 0) r.GpuTemp = v;
                if (nvmlDeviceGetClockInfo(nvmlDev, 0, out v) == 0) r.GpuClockMHz = v;
                if (nvmlDeviceGetClockInfo(nvmlDev, 2, out v) == 0) r.GpuMemClockMHz = v;
                if (nvmlDeviceGetPowerUsage(nvmlDev, out v) == 0) r.GpuPowerW = v / 1000.0;
                if (nvmlDeviceGetFanSpeed(nvmlDev, out v) == 0) r.GpuFanPct = v;
            }
            catch { }
        }

        void ReadNvapiVoltage(Reading r)
        {
            if (!nvapiReady || nvapiVolt == null || nvapiBuf == IntPtr.Zero) return;
            try
            {
                for (int i = 0; i < 19; i++) Marshal.WriteInt32(nvapiBuf, i * 4, 0);
                // NV_GPU_CLIENT_VOLT_RAILS_STATUS_V1: version = (1 << 16) | 76, rail[0].currVolt_uV at offset 40
                Marshal.WriteInt32(nvapiBuf, 0, (1 << 16) | 76);
                if (nvapiVolt(nvapiGpu, nvapiBuf) == 0)
                {
                    int uv = Marshal.ReadInt32(nvapiBuf, 40);
                    if (uv > 100000 && uv < 3000000) r.GpuVoltageV = uv / 1000000.0;
                }
            }
            catch { }
        }

        // ---- MSI Afterburner shared memory (MAHMSharedMemory)
        // Header (32 bytes): signature (4 "MAHM"), version (4), headerSize (4), numEntries (4), entrySize (4), time (4), numGpuEntries (4), gpuEntrySize (4)
        // Entry: szSrcName[260], szSrcUnits[260], szLocalizedSrcName[260], szLocalizedSrcUnits[260], szRecommendedFormat[260], float data (offset 1300)
        static void ReadAfterburner(Reading r)
        {
            try
            {
                using (MemoryMappedFile mmf = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read))
                using (MemoryMappedViewAccessor view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    if (view.Capacity < 32) return;
                    uint sig = view.ReadUInt32(0);
                    if (sig != 0x4D41484D && sig != 0x4D48414D) return; // "MAHM"
                    int headerSize = view.ReadInt32(8);
                    int count = view.ReadInt32(12);
                    int entrySize = view.ReadInt32(16);
                    if (headerSize < 24 || entrySize < 1304 || count <= 0 || count > 512) return;
                    byte[] nameBuf = new byte[260];
                    for (int i = 0; i < count; i++)
                    {
                        long off = headerSize + (long)i * entrySize;
                        if (off + 1304 > view.Capacity) break;
                        float val = view.ReadSingle(off + 1300);
                        if (float.IsNaN(val) || float.IsInfinity(val) || val > 1e10f) continue;
                        view.ReadArray(off, nameBuf, 0, 260);
                        string name = ReadCString(nameBuf);
                        ApplyNamedSensor(r, name, val);
                    }
                }
            }
            catch { }
        }

        // ---- HWiNFO64 shared memory (Global\HWiNFO_SENS_SM2)
        // Header: sig(4 "HWiS"), version(4), revision(4), pollTime(8), sensorOffset(4), sensorSize(4), sensorCount(4), readingOffset(4), readingSize(4), readingCount(4)
        // Reading: type(4), sensorIdx(4), id(4), labelOrig[128], labelUser[128], unit[16], double value (offset 284)
        static void ReadHwInfo(Reading r)
        {
            try
            {
                using (MemoryMappedFile mmf = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read))
                using (MemoryMappedViewAccessor view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    if (view.Capacity < 44) return;
                    uint sig = view.ReadUInt32(0);
                    if (sig != 0x53695748) return; // "HWiS"
                    int readingOffset = view.ReadInt32(32);
                    int readingSize = view.ReadInt32(36);
                    int readingCount = view.ReadInt32(40);
                    if (readingOffset <= 0 || readingSize < 292 || readingCount <= 0 || readingCount > 4096) return;
                    byte[] labelBuf = new byte[128];
                    for (int i = 0; i < readingCount; i++)
                    {
                        long off = readingOffset + (long)i * readingSize;
                        if (off + 292 > view.Capacity) break;
                        int type = view.ReadInt32(off); // 1=Temp, 2=Volt, 3=Fan, 4=Current, 5=Power, 6=Clock, 7=Usage
                        double val = view.ReadDouble(off + 284);
                        if (double.IsNaN(val) || double.IsInfinity(val)) continue;
                        view.ReadArray(off + 12, labelBuf, 0, 128);
                        string name = ReadCString(labelBuf);
                        ApplyHwInfoSensor(r, type, name, val);
                    }
                }
            }
            catch { }
        }

        static void ApplyNamedSensor(Reading r, string name, double val)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (name.Equals("CPU temperature", StringComparison.OrdinalIgnoreCase)) { if (double.IsNaN(r.CpuTemp)) r.CpuTemp = val; }
            else if (name.Equals("CPU power", StringComparison.OrdinalIgnoreCase)) { if (double.IsNaN(r.CpuPowerW)) r.CpuPowerW = val; }
            else if (name.Equals("CPU clock", StringComparison.OrdinalIgnoreCase)) { if (val > 100) r.CpuGHz = val / 1000.0; }
            else if (name.Equals("GPU temperature", StringComparison.OrdinalIgnoreCase)) { if (double.IsNaN(r.GpuTemp)) r.GpuTemp = val; }
            else if (name.Equals("Core clock", StringComparison.OrdinalIgnoreCase)) { if (double.IsNaN(r.GpuClockMHz)) r.GpuClockMHz = val; }
            else if (name.Equals("Memory clock", StringComparison.OrdinalIgnoreCase)) { if (double.IsNaN(r.GpuMemClockMHz)) r.GpuMemClockMHz = val; }
            else if (name.Equals("Power", StringComparison.OrdinalIgnoreCase) || name.Equals("GPU power", StringComparison.OrdinalIgnoreCase)) { if (double.IsNaN(r.GpuPowerW)) r.GpuPowerW = val; }
            else if (name.Equals("Fan speed", StringComparison.OrdinalIgnoreCase)) { if (double.IsNaN(r.GpuFanPct)) r.GpuFanPct = val; }
            else if (name.Equals("GPU voltage", StringComparison.OrdinalIgnoreCase)) { if (double.IsNaN(r.GpuVoltageV)) r.GpuVoltageV = val > 10 ? val / 1000.0 : val; }
        }

        static void ApplyHwInfoSensor(Reading r, int type, string name, double val)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (type == 1) // Temperature
            {
                if (double.IsNaN(r.CpuTemp) && (name.IndexOf("CPU (Tctl/Tdie)", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("CPU Package", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.Equals("CPU", StringComparison.OrdinalIgnoreCase)))
                    r.CpuTemp = val;
                else if (double.IsNaN(r.GpuTemp) && name.Equals("GPU Temperature", StringComparison.OrdinalIgnoreCase))
                    r.GpuTemp = val;
            }
            else if (type == 5) // Power
            {
                if (double.IsNaN(r.CpuPowerW) && (name.IndexOf("CPU Package Power", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.Equals("CPU Power", StringComparison.OrdinalIgnoreCase)))
                    r.CpuPowerW = val;
                else if (double.IsNaN(r.GpuPowerW) && name.IndexOf("GPU Power", StringComparison.OrdinalIgnoreCase) >= 0)
                    r.GpuPowerW = val;
            }
            else if (type == 2) // Voltage
            {
                if (double.IsNaN(r.GpuVoltageV) && name.IndexOf("GPU Core Voltage", StringComparison.OrdinalIgnoreCase) >= 0)
                    r.GpuVoltageV = val > 10 ? val / 1000.0 : val;
            }
            else if (type == 6) // Clock
            {
                if (double.IsNaN(r.GpuClockMHz) && name.Equals("GPU Clock", StringComparison.OrdinalIgnoreCase))
                    r.GpuClockMHz = val;
                else if (double.IsNaN(r.GpuMemClockMHz) && name.Equals("GPU Memory Clock", StringComparison.OrdinalIgnoreCase))
                    r.GpuMemClockMHz = val;
            }
            else if (type == 3) // Fan
            {
                if (double.IsNaN(r.GpuFanPct) && name.IndexOf("GPU Fan", StringComparison.OrdinalIgnoreCase) >= 0 && val <= 100)
                    r.GpuFanPct = val;
            }
        }

        static string ReadCString(byte[] buf)
        {
            int len = Array.IndexOf(buf, (byte)0);
            if (len < 0) len = buf.Length;
            return Encoding.ASCII.GetString(buf, 0, len).Trim();
        }

        public void Dispose()
        {
            if (cpuReader != null) { cpuReader.Dispose(); cpuReader = null; }
            if (nvapiBuf != IntPtr.Zero) { Marshal.FreeHGlobal(nvapiBuf); nvapiBuf = IntPtr.Zero; }
            if (nvmlReady) { nvmlReady = false; try { nvmlShutdown(); } catch { } }
        }
    }
}
