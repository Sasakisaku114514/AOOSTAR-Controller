using System.Text.Json;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Tests.Protocol;

/// <summary>
/// V0.07 协议增益字段（SDS §2.2 / §2.3）：<c>reading.hardware</c> 与
/// <c>gpuAdapters[].isIntegrated/memoryTotalMb</c>。
/// </summary>
/// <remarks>
/// 三个约束必须同时成立：①有归因时字段出现在线路上；②无归因时<b>省略</b>（旧端无感、
/// 报文不长胖）；③旧 JSON（没有该字段）反序列化后为 <c>null</c> 而不是默认值 0/空串——
/// 「没有归因」与「归因到一块空名字的硬件」是两件事。
/// </remarks>
public sealed class HardwareAttributionDtoTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 5, 8, 0, 0, TimeSpan.Zero);

    private static SensorReading Reading(string? hardware) => new(
        new SensorId("gpu.aaaa1111.temperature"),
        SensorKind.Temperature,
        55,
        "°C",
        T0,
        CapabilityState.Supported,
        ErrorCode.Ok,
        hardware);

    [Fact]
    public void 读数带硬件名时序列化hardware字段()
    {
        var json = JsonSerializer.Serialize(
            ReadingDto.ToDto(Reading("AMD Radeon(TM) 890M Graphics")),
            ProtocolJson.Options);

        Assert.Equal(
            "{\"id\":\"gpu.aaaa1111.temperature\",\"kind\":0,\"value\":55,\"unit\":\"°C\",\"state\":0,\"code\":0," +
            "\"ts\":\"2026-11-05T08:00:00+00:00\",\"hardware\":\"AMD Radeon(TM) 890M Graphics\"}",
            json);
    }

    [Fact]
    public void 读数无硬件名时省略hardware字段()
    {
        var json = JsonSerializer.Serialize(ReadingDto.ToDto(Reading(hardware: null)), ProtocolJson.Options);

        // null 省略由协议的 WhenWritingNull 保证：旧客户端读到的报文与升级前逐字节相同。
        Assert.DoesNotContain("hardware", json, StringComparison.Ordinal);
        Assert.Equal(
            "{\"id\":\"gpu.aaaa1111.temperature\",\"kind\":0,\"value\":55,\"unit\":\"°C\",\"state\":0,\"code\":0," +
            "\"ts\":\"2026-11-05T08:00:00+00:00\"}",
            json);
    }

    [Fact]
    public void 旧报文反序列化后hardware为null()
    {
        const string Legacy =
            "{\"id\":\"cpu.temperature.package\",\"kind\":1,\"value\":61.5,\"unit\":\"°C\"," +
            "\"state\":0,\"code\":0,\"ts\":\"2026-11-05T08:00:00+00:00\"}";

        var dto = JsonSerializer.Deserialize<ReadingDto>(Legacy, ProtocolJson.Options);

        Assert.NotNull(dto);
        Assert.Null(dto!.Hardware);
        Assert.Equal(61.5, dto.Value);
    }

    [Fact]
    public void 投影读数时原样传递硬件名()
    {
        var dto = ReadingDto.ToDto(Reading("Samsung SSD 990 PRO 2TB"));

        Assert.Equal("Samsung SSD 990 PRO 2TB", dto.Hardware);
    }

    [Fact]
    public void GPU适配器序列化核显与显存字段()
    {
        var adapter = new GpuAdapterInfo(
            "AMD Radeon(TM) 890M Graphics",
            DriverVersion: 0,
            IsPrimary: true,
            IsVirtual: false,
            IsIntegrated: true,
            MemoryTotalMb: 16384);

        var json = JsonSerializer.Serialize(adapter, ProtocolJson.Options);

        Assert.Equal(
            "{\"name\":\"AMD Radeon(TM) 890M Graphics\",\"driverVersion\":0,\"isPrimary\":true," +
            "\"isVirtual\":false,\"isIntegrated\":true,\"memoryTotalMb\":16384}",
            json);
    }

    [Fact]
    public void GPU适配器未知显存时省略memoryTotalMb()
    {
        var adapter = new GpuAdapterInfo("NVIDIA GeForce RTX 5090", 0, IsPrimary: false, IsVirtual: false);

        var json = JsonSerializer.Serialize(adapter, ProtocolJson.Options);

        Assert.DoesNotContain("memoryTotalMb", json, StringComparison.Ordinal);
        Assert.Contains("\"isIntegrated\":false", json, StringComparison.Ordinal);
    }
}
