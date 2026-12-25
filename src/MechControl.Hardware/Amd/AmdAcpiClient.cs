using System.Management;

namespace MechControl.Hardware.Amd;

public sealed class AmdAcpiObjectInfo
{
    public uint Id { get; set; }
    public string HexId => $"0x{Id:X8}";
    public uint? Min { get; set; }
    public uint? Max { get; set; }
    public uint? Stepping { get; set; }
    public uint? CurrentValue { get; set; }
    public string RawValuesSummary { get; set; } = string.Empty;
}

public sealed class AmdAcpiProbeResult
{
    public bool Available { get; set; }
    public string? Error { get; set; }
    public string? InstanceName { get; set; }
    public uint? Version { get; set; }
    public List<uint> ObjectIds { get; set; } = new();
    public List<uint> ObjectIds2 { get; set; } = new();
    public List<AmdAcpiObjectInfo> Objects { get; set; } = new();
}

/// <summary>
/// 只读枚举 root\WMI\AMD_ACPI（AMD Overclocking / AOD WMI 接口）。
/// 本类不执行任何 RunCommand 写入调用，仅做安全探测。
/// </summary>
public sealed class AmdAcpiClient
{
    public AmdAcpiProbeResult ProbeReadOnly()
    {
        var result = new AmdAcpiProbeResult();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AMD_ACPI");
            ManagementObject? instance = null;
            foreach (ManagementObject obj in searcher.Get())
            {
                instance = obj;
                break;
            }

            if (instance == null)
            {
                result.Error = "未在 root\\WMI 找到 AMD_ACPI 实例";
                return result;
            }

            using (instance)
            {
                result.Available = true;
                result.InstanceName = instance["InstanceName"]?.ToString();

                // QueryVersion
                try
                {
                    using var verOut = instance.InvokeMethod("QueryVersion", null, null);
                    if (verOut?["version"] != null)
                    {
                        result.Version = Convert.ToUInt32(verOut["version"]);
                    }
                }
                catch (ManagementException mex) when (mex.ErrorCode == ManagementStatus.NotSupported)
                {
                    result.Error = "本机 BIOS 未启用 AMD_ACPI AOD 方法（CPU 功耗墙由 EC 0x0783~0x0786 接管）";
                }
                catch { /* 忽略单个方法不支持 */ }

                // GetObjectID
                result.ObjectIds = ExtractUintArray(instance, "GetObjectID", "pack");
                // GetObjectID2
                result.ObjectIds2 = ExtractUintArray(instance, "GetObjectID2", "pack");

                var allIds = result.ObjectIds.Concat(result.ObjectIds2).Distinct().Take(128);
                foreach (uint id in allIds)
                {
                    var info = new AmdAcpiObjectInfo { Id = id };
                    try
                    {
                        using var inParams = instance.GetMethodParameters("GetMinMaxSteppingValues");
                        inParams["ID"] = id;
                        using var outParams = instance.InvokeMethod("GetMinMaxSteppingValues", inParams, null);
                        if (outParams?["pack"] is ManagementBaseObject pack)
                        {
                            var vals = ExtractPackValues(pack);
                            info.RawValuesSummary = string.Join(", ", vals);
                            if (vals.Count >= 3)
                            {
                                info.Min = vals[0];
                                info.Max = vals[1];
                                info.Stepping = vals[2];
                            }
                        }
                    }
                    catch { /* 某些 ID 可能无 Min/Max 属性 */ }

                    try
                    {
                        using var inParams = instance.GetMethodParameters("Getdvalues");
                        inParams["ID"] = id;
                        using var outParams = instance.InvokeMethod("Getdvalues", inParams, null);
                        if (outParams?["pack"] is ManagementBaseObject pack)
                        {
                            var vals = ExtractPackValues(pack);
                            if (vals.Count > 0) info.CurrentValue = vals[0];
                        }
                    }
                    catch { /* 忽略 */ }

                    result.Objects.Add(info);
                }
            }
        }
        catch (Exception ex)
        {
            result.Available = false;
            result.Error = ex.Message;
        }

        return result;
    }

    private static List<uint> ExtractUintArray(ManagementObject instance, string methodName, string outPropName)
    {
        var list = new List<uint>();
        try
        {
            using var outParams = instance.InvokeMethod(methodName, null, null);
            if (outParams?[outPropName] is ManagementBaseObject pack)
            {
                list.AddRange(ExtractPackValues(pack));
            }
        }
        catch { /* 方法可能不可用 */ }
        return list;
    }

    private static List<uint> ExtractPackValues(ManagementBaseObject pack)
    {
        var list = new List<uint>();
        foreach (PropertyData prop in pack.Properties)
        {
            if (prop.Value is Array arr)
            {
                foreach (var item in arr)
                {
                    if (item != null && TryConvertUInt32(item, out uint u))
                    {
                        list.Add(u);
                    }
                }
            }
            else if (prop.Name.Contains("ID", StringComparison.OrdinalIgnoreCase) &&
                     prop.Value != null &&
                     TryConvertUInt32(prop.Value, out uint u))
            {
                list.Add(u);
            }
        }
        return list;
    }

    private static bool TryConvertUInt32(object item, out uint value)
    {
        try
        {
            value = Convert.ToUInt32(item);
            return true;
        }
        catch
        {
            value = 0;
            return false;
        }
    }
}
