using AOOSTAR.Application.Display;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// 显示/触控编排（SDS §5.7 #72 / #74 / #77 / #79 / #80.0 / #81；AT-3..AT-9、AT-12..AT-15）。
/// </summary>
/// <para>
/// 本文件的断言几乎全部落在<b>调用序列与计数</b>上，而不是返回值上。原因是这一层的错误形态
/// 恰好都是"结果看起来对、过程做错了"：重复绑定（每次点按钮都跑一次裸 syscall）、
/// 关屏时误改绑（用户开屏后手指失灵）、读回不符却报成功（屏幕黑了但 UI 说切好了）、
/// 端口失败却不回滚（用户停在半成品拓扑上）。只断言 <c>Ok</c> 的用例对这些错误全部免疫。
/// </para>
public sealed class DisplaySessionServiceTests
{
    // ---------- AT-4：模式幂等 ----------

    [Fact]
    public async Task 已是1080p时设分辨率零调用()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal() });

        var result = await harness.Service.ApplyNativeResolutionAsync();

        Assert.True(result.Ok);
        Assert.Equal(DisplayCode.Ok, result.Code);
        Assert.Equal(0, harness.Platform.SetModeCalls);
        Assert.Contains(result.Evidence, line => line.Contains("已在 1920×1080", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 非1080p时调用一次SetMode且目标为1920x1080()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(mode: DisplayTestData.Mode720p) });

        var result = await harness.Service.ApplyNativeResolutionAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.SetModeCalls);
        Assert.Equal((1920, 1080), harness.Platform.LastSetMode);
    }

    [Fact]
    public async Task 识别不出小屏而兜底时证据里标注降级()
    {
        // #73.2 ⑤：识别不出小屏（多屏且无 INTERNAL 标识、无 GEM12 友好名）时兜底到一块**活动**屏，
        // 但**必须**带 degraded 信号。只返回一块屏而不带信号，等于把降级变成不可观测——
        // 用户会以为"全屏就在小屏上"，而实际上窗口在外接屏。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[]
        {
            DisplayTestData.External(gdi: @"\\.\DISPLAY2", bounds: DisplayTestData.RightScreen, targetId: 201),
            DisplayTestData.External(gdi: @"\\.\DISPLAY3", bounds: DisplayTestData.FullHd, friendlyName: "Primary", targetId: 202),
        });

        var result = await harness.Service.ApplyNativeResolutionAsync();

        Assert.True(result.Ok);
        Assert.Contains(result.Evidence, line => line == "degraded=true");

        // 落点（SDS §5.5）：非主屏那块 = DISPLAY2（DISPLAY3 在桌面原点，是主屏）。
        Assert.Contains(
            result.Evidence,
            line => line.StartsWith("target=", StringComparison.Ordinal) && line.EndsWith("DISPLAY2", StringComparison.Ordinal));
    }

    // ---------- AT-5：端口"受理了但读回不符" ----------

    [Fact]
    public async Task 端口读回不符时设分辨率返回失败()
    {
        // 端口已经"受理"（内部调用返回成功）但读回还是 720p。此时若报成功，
        // 用户会盯着一个 720p 的界面看"已设置 1920×1080"。成功判定只有一个来源：读回。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(mode: DisplayTestData.Mode720p) });
        harness.Platform.SetModeResult = DisplayOperationResult.Failure(
            DisplayCode.ReadbackMismatch,
            "读回与请求不符",
            "rc=0",
            "readback=1280x720");

        var result = await harness.Service.ApplyNativeResolutionAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.ReadbackMismatch, result.Code);
        Assert.Equal(1, harness.Platform.SetModeCalls);
    }

    [Fact]
    public async Task 没有活动屏时设分辨率返回NoActiveDisplay()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(active: false) });

        var result = await harness.Service.ApplyNativeResolutionAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.NoActiveDisplay, result.Code);
        Assert.Equal(0, harness.Platform.SetModeCalls);
    }

    // ---------- #81.3：远程会话的第一个判断 ----------

    [Fact]
    public async Task 远程会话时设分辨率直接返回RemoteSession且零读状态()
    {
        // #81.3 要求 F1 的第一个判断就是 RemoteSession。晚一步就会真的执行 SetMode——
        // 那写的是机器级显示库，退出也不还原（#74.5）。
        using var harness = new DisplayHarness { RemoteSession = true };
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal(mode: DisplayTestData.Mode720p) });

        var result = await harness.Service.ApplyNativeResolutionAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.RemoteSession, result.Code);
        Assert.Empty(harness.Platform.Calls);
        Assert.Equal(0, harness.Platform.SetModeCalls);
    }

    [Fact]
    public async Task 远程会话时切换拓扑直接返回RemoteSession且不查看门狗()
    {
        // 顺序判据：若 S1 在前，远程会话会先拿到 WatchdogNotAlive——那是误导性结论
        // （远程会话根本不跑这套兜底），而 #81.3 明确要求 F3 的第一个判断即 RemoteSession。
        using var harness = new DisplayHarness { RemoteSession = true };
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External() },
            hasPhysicalExternal: true);

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.RemoteSession, result.Code);
        Assert.DoesNotContain("IsWatchdogAlive", harness.Platform.Calls);
        Assert.Equal(0, harness.Platform.ShowOnlyExternalCalls);
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);
    }

    // ---------- AT-3：绑定幂等 ----------

    [Fact]
    public async Task 物理触控已全部绑定时零调用()
    {
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        harness.Platform.State = DisplayTestData.State(new[] { builtIn });
        harness.Platform.Bindings = new[]
        {
            DisplayTestData.Bound(DisplayTestData.PhysicalTouch(), builtIn.GdiDeviceName),
        };

        var result = await harness.Service.BindTouchToBuiltInAsync();

        Assert.True(result.Ok);
        Assert.Equal(0, harness.Platform.BindTouchToCalls);
    }

    [Fact]
    public async Task 幂等判定以设备自身映射名为准而不是端口视图的映射字段()
    {
        // 端口视图说"已绑到小屏"（MappedGdiName 填了），但设备自己报的是未映射。
        // 若幂等判定直接信端口视图，就会零调用返回成功——用户看到"已绑定"，手指没有任何反应。
        // #76.5 要求判定是纯函数 Match(设备, 显示器)，输入是设备自己报的映射名。
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        var unmapped = DisplayTestData.PhysicalTouch(monitorGdiName: null);

        harness.Platform.State = DisplayTestData.State(new[] { builtIn });
        harness.Platform.Bindings = new[] { DisplayTestData.Bound(unmapped, builtIn.GdiDeviceName) };
        harness.Platform.BindingsAfterBind = new[]
        {
            DisplayTestData.Bound(DisplayTestData.PhysicalTouch(monitorGdiName: builtIn.GdiDeviceName), builtIn.GdiDeviceName),
        };

        var result = await harness.Service.BindTouchToBuiltInAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.BindTouchToCalls);
    }

    [Fact]
    public async Task 路径未知时绑定证据标出身份降级()
    {
        // SDS §5.7：370 的内建屏没有 EDID，路径里的 UID 段还会随重插变化，某些驱动干脆不回
        // target 名——设备侧 path 只能是 null。此时判定仍然成立（退化到 IsInternal + TargetId），
        // 但证据必须写明这是降级口径：否则"按 path 逐字相等"与"按编号判中"在事后无法区分，
        // 而换一个扩展坞就绑错时，唯一的线索就是这一行。
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();

        harness.Platform.State = DisplayTestData.State(new[] { builtIn });
        harness.Platform.Bindings = new[]
        {
            DisplayTestData.Bound(DisplayTestData.PhysicalTouch(monitorGdiName: builtIn.GdiDeviceName), builtIn.GdiDeviceName),
        };

        var result = await harness.Service.BindTouchToBuiltInAsync();

        Assert.True(result.Ok);
        Assert.Contains(result.Evidence, line => line.Contains("identity=degraded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 路径已知时绑定证据不标降级()
    {
        // 反证：两侧都有 path 时判定走首选口径，证据里不该再出现 degraded——
        // 否则标注会退化成"永远存在的一行字"，真降级反而看不见。
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();

        harness.Platform.State = DisplayTestData.State(new[] { builtIn });
        harness.Platform.Bindings = new[]
        {
            DisplayTestData.Bound(
                DisplayTestData.PhysicalTouch(
                    monitorGdiName: builtIn.GdiDeviceName,
                    monitorDevicePath: builtIn.MonitorDevicePath),
                builtIn.GdiDeviceName),
        };

        var result = await harness.Service.BindTouchToBuiltInAsync();

        Assert.True(result.Ok);
        Assert.Contains(result.Evidence, line => line.Contains("MPI7003 ✓", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Evidence, line => line.Contains("identity=degraded", StringComparison.Ordinal));
    }

    // ---------- AT-15：默认集合只含物理 HID ----------

    [Fact]
    public async Task 虚拟触控不在默认绑定集合且证据逐条标注已跳过()
    {
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        var physical = DisplayTestData.PhysicalTouch(monitorGdiName: null);
        var remote = DisplayTestData.RemoteTouch();

        harness.Platform.State = DisplayTestData.State(new[] { builtIn });
        harness.Platform.Bindings = new[]
        {
            DisplayTestData.Unmapped(physical),
            DisplayTestData.Unmapped(remote),
        };
        harness.Platform.BindingsAfterBind = new[]
        {
            DisplayTestData.Bound(physical with { MonitorGdiName = builtIn.GdiDeviceName }, builtIn.GdiDeviceName),
            DisplayTestData.Unmapped(remote),
        };

        var result = await harness.Service.BindTouchToBuiltInAsync();

        // 结果 Ok 本身就证明虚拟设备"未绑定"没有被当成失败：默认集合里根本没有它。
        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.BindTouchToCalls);
        Assert.Contains(result.Evidence, line => line.Contains("已跳过（远程触控）", StringComparison.Ordinal));
        Assert.Contains(result.Evidence, line => line.Contains("VIRTUAL_DIGITIZER", StringComparison.Ordinal));

        // §4.7 第 6 条：传给端口的必须是**子集**（默认只有物理 HID）。
        Assert.NotNull(harness.Platform.LastBindDevices);
        Assert.Single(harness.Platform.LastBindDevices!);
        Assert.True(harness.Platform.LastBindDevices![0].IsPhysicalHid);
    }

    [Fact]
    public async Task 显式勾选时按勾选集合绑定且证据说明含非物理设备()
    {
        // #78.3 / MX-C9：被排除的设备需**逐设备勾选**后才参与。显式勾选必须能真的带上它，
        // 否则"逐设备勾选"是死功能；同时证据里必须留痕，事后才查得出"这次绑定含远程输入"。
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        var physical = DisplayTestData.PhysicalTouch(monitorGdiName: null);
        var remote = DisplayTestData.RemoteTouch();

        harness.Platform.State = DisplayTestData.State(new[] { builtIn });
        harness.Platform.Bindings = new[]
        {
            DisplayTestData.Unmapped(physical),
            DisplayTestData.Unmapped(remote),
        };
        harness.Platform.BindingsAfterBind = new[]
        {
            DisplayTestData.Bound(physical with { MonitorGdiName = builtIn.GdiDeviceName }, builtIn.GdiDeviceName),
            DisplayTestData.Bound(remote with { MonitorGdiName = builtIn.GdiDeviceName }, builtIn.GdiDeviceName),
        };

        var result = await harness.Service.BindTouchToBuiltInAsync(new[] { physical, remote });

        Assert.True(result.Ok);
        Assert.Equal(2, harness.Platform.LastBindDevices!.Count);
        Assert.Contains(result.Evidence, line => line.Contains("非物理 HID", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 显式勾选里不在当前枚举的设备被剔除并在证据里说明()
    {
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        var gone = DisplayTestData.PhysicalTouch(productName: "MPI7003-GONE");

        harness.Platform.State = DisplayTestData.State(new[] { builtIn });
        harness.Platform.Bindings = Array.Empty<TouchBindingView>();

        var result = await harness.Service.BindTouchToBuiltInAsync(new[] { gone });

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.NoTouchDevice, result.Code);
        Assert.Equal(0, harness.Platform.BindTouchToCalls);
        Assert.Contains(result.Evidence, line => line.Contains("已剔除", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 没有物理触控时返回NoTouchDevice()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal() });
        harness.Platform.Bindings = new[] { DisplayTestData.Unmapped(DisplayTestData.RemoteTouch()) };

        var result = await harness.Service.BindTouchToBuiltInAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.NoTouchDevice, result.Code);
        Assert.Equal(0, harness.Platform.BindTouchToCalls);
    }

    // ---------- AT-7：前置条件（F2 四码 + F3 三码） ----------

    [Fact]
    public async Task 没有小屏时绑定返回NoBuiltIn()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[]
        {
            DisplayTestData.External(gdi: @"\\.\DISPLAY1", bounds: DisplayTestData.FullHd),
            DisplayTestData.External(gdi: @"\\.\DISPLAY2"),
        });
        harness.Platform.Bindings = new[] { DisplayTestData.Unmapped(DisplayTestData.PhysicalTouch()) };

        var result = await harness.Service.BindTouchToBuiltInAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.NoBuiltIn, result.Code);
        Assert.Equal(0, harness.Platform.BindTouchToCalls);
    }

    [Fact]
    public async Task 小屏不活动时绑定返回BuiltInInactive()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(active: false), DisplayTestData.External() },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);
        harness.Platform.Bindings = new[] { DisplayTestData.Unmapped(DisplayTestData.PhysicalTouch(monitorGdiName: @"\\.\DISPLAY2")) };

        var result = await harness.Service.BindTouchToBuiltInAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.BuiltInInactive, result.Code);
        Assert.Equal(0, harness.Platform.BindTouchToCalls);
    }

    [Fact]
    public async Task 触控映射接口缺失时原样透出端口错误码()
    {
        // #77.2：按名取不到导出 → TouchMappingApiMissing。这个判定只能由实现层做
        // （它才知道 GetProcAddress 的结果），应用层的义务是<b>不吞掉</b>它、也不改写成别的码。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal() });
        harness.Platform.Bindings = new[] { DisplayTestData.Unmapped(DisplayTestData.PhysicalTouch(monitorGdiName: null)) };
        harness.Platform.BindResult = DisplayOperationResult.Failure(DisplayCode.TouchMappingApiMissing, "win32u 导出缺失");

        var result = await harness.Service.BindTouchToBuiltInAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.TouchMappingApiMissing, result.Code);
        Assert.Equal(1, harness.Platform.BindTouchToCalls);
    }

    [Fact]
    public async Task 端口报成功但读回仍未绑定时返回ReadbackMismatch()
    {
        // P2-14：最终结果 = 端口 Ok ∧ 读回成立。只认端口那一个，就会出现
        // "结果 Ok、证据写着 ✗"的组合——用户只能自己去发现哪个字是对的。
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        var unmapped = DisplayTestData.PhysicalTouch(monitorGdiName: null);
        harness.Platform.State = DisplayTestData.State(new[] { builtIn });
        harness.Platform.Bindings = new[] { DisplayTestData.Unmapped(unmapped) };
        harness.Platform.BindingsAfterBind = new[] { DisplayTestData.Unmapped(unmapped) };

        var result = await harness.Service.BindTouchToBuiltInAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.ReadbackMismatch, result.Code);
        Assert.Equal(1, harness.Platform.BindTouchToCalls);
    }

    [Fact]
    public async Task 看门狗未存活时禁止切换拓扑且零调用()
    {
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        harness.Platform.State = DisplayTestData.State(new[] { builtIn, DisplayTestData.External() }, hasPhysicalExternal: true);
        harness.Platform.WatchdogAlive = false;

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.WatchdogNotAlive, result.Code);
        Assert.Equal(0, harness.Platform.ShowOnlyExternalCalls);
        Assert.Equal(0, harness.Platform.ShowOnlyInternalCalls);

        // 事前拒绝（S1，拓扑还没动）不回滚：用旧快照覆盖一套没被改过的配置，
        // 会让屏幕白抖一次，而且旧快照可能比当前配置更旧。
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);

        // S1 必须在最前：它是"切坏了还有人回滚"的唯一保证。
        Assert.Equal("IsWatchdogAlive", harness.Platform.Calls[0]);
    }

    /// <summary>AT-14（X1 审核补标注）：只剩虚拟外接屏时关屏会失去唯一实体显示，必须拒绝且零调用。</summary>
    [Fact]
    public async Task 只剩虚拟外接屏时拒绝关屏且不调用切换()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.Virtual() },
            hasPhysicalExternal: false,
            hasVirtualExternal: true);

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.BlockedByVirtualOnly, result.Code);
        Assert.Equal(0, harness.Platform.ShowOnlyExternalCalls);
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);
    }

    [Fact]
    public async Task 没有物理外接屏时拒绝关屏且不调用切换()
    {
        // 370 现态（只有一块屏）就是这条分支：MX-C5a 的判据。"切了就没画面"必须在动手之前拦下。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(new[] { DisplayTestData.Internal() });

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.NoExternalDisplay, result.Code);
        Assert.Equal(0, harness.Platform.ShowOnlyExternalCalls);

        // S3 之前拓扑没动过 → 不回滚（同样是"事前拒绝"这一类）。
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);
    }

    // ---------- S4：快照先于 S5 ----------

    [Fact]
    public async Task 快照写入失败时中止切换且证据含端口返回码()
    {
        // §4.7 第 7 条：S5 之前快照没写成 → 回滚没有依据 → 不得发起 S5。
        // P1-11：证据必须带端口的 Code，否则"失败"无法区分磁盘满与平台不可用。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External() },
            hasPhysicalExternal: true);
        harness.Platform.CaptureResult = DisplayOperationResult.Failure(DisplayCode.PlatformUnavailable, "写 display-backup.json 失败", "rc=5");

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PlatformUnavailable, result.Code);
        Assert.Equal(1, harness.Platform.CaptureBackupCalls);
        Assert.Equal(0, harness.Platform.ShowOnlyExternalCalls);
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);
        Assert.Contains(result.Evidence, line => line == "capture=PlatformUnavailable");
    }

    [Fact]
    public async Task 快照写入入口单独调用时失败也带Code()
    {
        using var harness = new DisplayHarness();
        harness.Platform.CaptureResult = DisplayOperationResult.Failure(DisplayCode.AccessDenied, "拒绝访问", "rc=5");

        var result = await harness.Service.CaptureBackupAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.AccessDenied, result.Code);
        Assert.Contains(result.Evidence, line => line == "capture=AccessDenied");
        Assert.Contains("\"action\":\"capture-backup\"", harness.LogLines[^1]);
    }

    // ---------- AT-8：关屏序列 + R-3 不改绑 ----------

    [Fact]
    public async Task 关屏序列为看门狗确认后写快照再切外接再读回且不改绑触控()
    {
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        var external = DisplayTestData.External();
        harness.Platform.State = DisplayTestData.State(new[] { builtIn, external }, hasPhysicalExternal: true);
        harness.Platform.StateAfterExternal = DisplayTestData.State(
            new[] { DisplayTestData.Internal(active: false), external },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);
        harness.Platform.Bindings = new[]
        {
            DisplayTestData.Bound(DisplayTestData.PhysicalTouch(), builtIn.GdiDeviceName),
        };

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.ShowOnlyExternalCalls);

        var showIndex = harness.IndexOf("ShowOnlyExternal");
        Assert.True(harness.IndexOf("IsWatchdogAlive") < showIndex, "看门狗确认必须在切换之前");
        Assert.True(harness.IndexOf("CaptureBackup") < showIndex, "快照必须在切换之前写成");
        Assert.Equal("ReadState", harness.Platform.Calls[showIndex + 1]); // 切换后立刻读回
        Assert.Contains(result.Evidence, line => line.StartsWith("readback=", StringComparison.Ordinal));

        // #79.7：预期 targetId 必须在 S5 之前算出来并交给端口（动手之后问端口等于没校验）。
        Assert.Equal(200u, harness.Platform.LastExpectedTargetId);

        // R-3：关内置屏不改绑触控。绑定目标此刻已不在活动拓扑里，改写映射既无意义，
        // 也会毁掉"开屏后按原样恢复"的参照（MX-C6 的判据就是"零 BindTouchTo"）。
        Assert.Equal(0, harness.Platform.BindTouchToCalls);
        Assert.DoesNotContain(harness.Platform.Calls, call => call.StartsWith("BindTouchTo", StringComparison.Ordinal));
        Assert.Contains(result.Evidence, line => line.Contains("R-3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 多块物理外接时预期target取主屏()
    {
        // #79.3 + B1.5-d §3.5 第 4 条：物理外接有多块 → 取持 MONITORINFOF_PRIMARY 的那块；
        // 原点只作退化（标志位读不到时才按原点，再退面积最大）。
        // 预期错一块，读回校验就会把"切到了另一块屏"当成成功。
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        var right = DisplayTestData.External(gdi: @"\\.\DISPLAY2", bounds: DisplayTestData.RightScreen, targetId: 201);
        var primary = DisplayTestData.External(
            gdi: @"\\.\DISPLAY3", bounds: DisplayTestData.FullHd, friendlyName: "Primary", targetId: 202, isPrimary: true);

        harness.Platform.State = DisplayTestData.State(new[] { builtIn, right, primary }, hasPhysicalExternal: true);
        harness.Platform.StateAfterExternal = DisplayTestData.State(
            new[] { DisplayTestData.Internal(active: false), right with { IsActive = false }, primary },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.True(result.Ok);
        Assert.Equal(202u, harness.Platform.LastExpectedTargetId);
    }

    // ---------- AT-9：开屏后必须重建绑定 ----------

    [Fact]
    public async Task 开屏后必须把触控绑回小屏()
    {
        using var harness = new DisplayHarness();
        var builtInOff = DisplayTestData.Internal(active: false);
        var external = DisplayTestData.External();
        var physical = DisplayTestData.PhysicalTouch(monitorGdiName: external.GdiDeviceName);

        harness.Platform.State = DisplayTestData.State(
            new[] { builtInOff, external },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);
        harness.Platform.StateAfterInternal = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External(active: false) },
            hasPhysicalExternal: true,
            topology: TopologyKind.InternalOnly);
        harness.Platform.Bindings = new[] { DisplayTestData.Bound(physical, external.GdiDeviceName, external.Bounds) };
        harness.Platform.BindingsAfterBind = new[]
        {
            // 读回必须体现"设备自己报的映射变了"，而不是只在视图里改 MappedGdiName：
            // 后者的判定链是设备 → 视图字段 → 结论，中间那一层完全由端口自证。
            DisplayTestData.Bound(physical with { MonitorGdiName = builtInOff.GdiDeviceName }, builtInOff.GdiDeviceName),
        };

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.ShowOnlyInternalCalls);
        Assert.Equal(1, harness.Platform.BindTouchToCalls);
        Assert.Equal(builtInOff.GdiDeviceName, harness.Platform.LastBindTarget?.GdiDeviceName);
        Assert.Contains(result.Evidence, line => line.Contains("MPI7003 ✓", StringComparison.Ordinal));

        // 开屏时也要传设备子集（§4.7 第 6 条），不能退化成"绑全部 TOUCH"。
        Assert.Single(harness.Platform.LastBindDevices!);
    }

    // ---------- AT-6：拓扑读回不符必须回滚 ----------

    [Fact]
    public async Task 拓扑读回不符时立即回滚并返回失败()
    {
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        harness.Platform.State = DisplayTestData.State(
            new[] { builtIn, DisplayTestData.External() },
            hasPhysicalExternal: true);
        // StateAfterExternal 保持 null：端口"受理了"，但活动集合里内置屏还在 → 读回不符。
        harness.Platform.RestoreResult = DisplayOperationResult.Success("已按快照恢复");

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.ReadbackMismatch, result.Code);
        Assert.True(harness.Platform.RestoreFromBackupCalls >= 1, "读回不符必须立刻回滚，不能等倒计时");
        Assert.Contains(result.Evidence, line => line.StartsWith("mismatch=", StringComparison.Ordinal));
        Assert.Contains(result.Evidence, line => line == "rollback=Ok");
        Assert.Contains("已按快照回滚", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 端口自身失败也必须回滚()
    {
        // SDS #80.8（新版）：S5 之后失败**一律**回滚，包括端口自己返回的失败。
        // 端口说 Ok==false 只代表"它自己没确认达成"，SetDisplayConfig 完全可能已经提交了一部分 path；
        // 不回滚就会把用户留在一套既不是旧配置也不是新配置的半成品拓扑上，而倒计时根本还没开始。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External() },
            hasPhysicalExternal: true);
        harness.Platform.ShowExternalResult = DisplayOperationResult.Failure(DisplayCode.TopologyFailed, "SetDisplayConfig 失败", "rc=31");

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.TopologyFailed, result.Code);
        Assert.True(harness.Platform.RestoreFromBackupCalls >= 1, "端口失败也必须回滚（#80.8）");
        Assert.Contains(result.Evidence, line => line == "rollback=Ok");
    }

    [Theory]
    [InlineData(DisplayCode.ReadbackMismatch)]
    [InlineData(DisplayCode.TopologyFailed)]
    [InlineData(DisplayCode.PlatformUnavailable)]
    public async Task 端口三类失败都回滚(DisplayCode portCode)
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External() },
            hasPhysicalExternal: true);
        harness.Platform.ShowExternalResult = DisplayOperationResult.Failure(portCode, "端口失败");

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(portCode, result.Code);
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);
    }

    [Fact]
    public async Task 回滚失败时透传回滚码并在消息里明说回滚失败()
    {
        // #80.8：回滚自身失败不得谎报。既不能沿用"已按快照回滚"，也不能发明新枚举值
        // （枚举是日志契约），所以透传 restore.Code 并在 Message 里给出唯一的自救路径。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External() },
            hasPhysicalExternal: true);
        harness.Platform.RestoreResult = DisplayOperationResult.Failure(DisplayCode.PlatformUnavailable, "恢复失败", "rc=31");
        // 读回不符（StateAfterExternal 为 null）触发回滚路径。
        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PlatformUnavailable, result.Code);
        Assert.Contains("回滚也失败", result.Message, StringComparison.Ordinal);
        Assert.Contains("Ctrl+Alt+F12", result.Message, StringComparison.Ordinal);
        Assert.Contains(result.Evidence, line => line == "rollback=PlatformUnavailable");

        // 日志的 rollback 字段语义是"回滚是否成立"，不是"尝试过回滚"。
        Assert.Contains("\"rollback\":false", harness.LogLines[^1]);
    }

    [Fact]
    public async Task 回滚成功时日志rollback字段为true()
    {
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External() },
            hasPhysicalExternal: true);
        harness.Platform.RestoreResult = DisplayOperationResult.Success("已按快照恢复");

        await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.Contains("\"rollback\":true", harness.LogLines[^1]);
    }

    // ---------- #79.7：targetId 必须参与读回 ----------

    [Fact]
    public async Task 读回的外部屏targetId与预期不符时返回ReadbackMismatch并回滚()
    {
        // 两块物理外接时，"切到外接成功"与"切到了另一块"在活动集合上完全同形（0 内置 + 1 外部）。
        // 不比对 targetId，这个错误会一路静默到用户在错误的屏上找窗口（§4.7 第 8 条）。
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        var external = DisplayTestData.External(targetId: 200);

        harness.Platform.State = DisplayTestData.State(new[] { builtIn, external }, hasPhysicalExternal: true);
        harness.Platform.StateAfterExternal = DisplayTestData.State(
            new[]
            {
                DisplayTestData.Internal(active: false),
                DisplayTestData.External(gdi: @"\\.\DISPLAY9", targetId: 999),
            },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.ReadbackMismatch, result.Code);
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);
        Assert.Contains(result.Evidence, line => line.Contains("expectedTargetId=200", StringComparison.Ordinal));
        Assert.Contains(result.Evidence, line => line.Contains("targetIdHit=False", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 开屏读回出现同时活动的内置与外接时返回ReadbackMismatch并回滚()
    {
        // 开屏的预期是"恰好 1 条内置 + 0 条外部"。#74/#79.7 要求读回校验覆盖这个负例：
        // 只写"至少 1 条内置"就会让"两屏都还亮着"被当成成功，而用户的画面此时是被复制/扩展的。
        using var harness = new DisplayHarness();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(active: false), DisplayTestData.External() },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);
        harness.Platform.StateAfterInternal = DisplayTestData.State(
            new[] { DisplayTestData.Internal(active: true), DisplayTestData.External(active: true) },
            hasPhysicalExternal: true,
            topology: TopologyKind.Extended);

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.ReadbackMismatch, result.Code);
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);
        Assert.Contains(result.Evidence, line => line.Contains("internal=1 external=1", StringComparison.Ordinal));
    }

    // ---------- AT-13：双态语义 ----------

    [Fact]
    public async Task 小屏活动时动作是仅外接()
    {
        using var harness = new DisplayHarness();
        var builtIn = DisplayTestData.Internal();
        var external = DisplayTestData.External();
        harness.Platform.State = DisplayTestData.State(new[] { builtIn, external }, hasPhysicalExternal: true);
        harness.Platform.StateAfterExternal = DisplayTestData.State(
            new[] { DisplayTestData.Internal(active: false), external },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.ShowOnlyExternalCalls);
        Assert.Equal(0, harness.Platform.ShowOnlyInternalCalls);
        Assert.Contains("\"action\":\"show-only-external\"", harness.LogLines[^1]);
    }

    [Fact]
    public async Task 小屏不活动时动作是仅内置()
    {
        using var harness = new DisplayHarness();
        var external = DisplayTestData.External();
        harness.Platform.State = DisplayTestData.State(
            new[] { DisplayTestData.Internal(active: false), external },
            hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);
        harness.Platform.StateAfterInternal = DisplayTestData.State(
            new[] { DisplayTestData.Internal(), DisplayTestData.External(active: false) },
            hasPhysicalExternal: true,
            topology: TopologyKind.InternalOnly);
        harness.Platform.Bindings = new[] { DisplayTestData.Unmapped(DisplayTestData.PhysicalTouch()) };
        harness.Platform.BindingsAfterBind = new[]
        {
            DisplayTestData.Bound(DisplayTestData.PhysicalTouch(), @"\\.\DISPLAY1"),
        };

        var result = await harness.Service.ToggleBuiltInDisplayAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.ShowOnlyInternalCalls);
        Assert.Equal(0, harness.Platform.ShowOnlyExternalCalls);
        Assert.Contains("\"action\":\"show-only-internal\"", harness.LogLines[^1]);
    }

    // ---------- S2 / S9 入口 ----------

    [Fact]
    public async Task 没有残留pending时不调ResolvePending且返回成功()
    {
        using var harness = new DisplayHarness();
        harness.Platform.Pending = null;

        var result = await harness.Service.TryResolvePendingAsync();

        Assert.True(result.Ok);
        Assert.Equal(0, harness.Platform.ResolvePendingCalls);
        Assert.Contains(result.Evidence, line => line.Contains("pending=none", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 有残留pending时调ResolvePending并透出结果()
    {
        using var harness = new DisplayHarness();
        harness.Platform.Pending = DisplayTestData.Pending();
        harness.Platform.ResolvePendingResult = DisplayOperationResult.Failure(DisplayCode.PendingUnresolved, "crc32 校验不过");

        var result = await harness.Service.TryResolvePendingAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.PendingUnresolved, result.Code);
        Assert.Equal(1, harness.Platform.ResolvePendingCalls);
        Assert.Contains(result.Evidence, line => line.Contains("phase=Applied", StringComparison.Ordinal));
        Assert.Contains(result.Evidence, line => line == "resolve=PendingUnresolved");
    }

    [Fact]
    public async Task 提交pending调CommitPending()
    {
        using var harness = new DisplayHarness();

        var result = await harness.Service.CommitPendingAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.CommitPendingCalls);
        Assert.Contains("\"action\":\"commit-pending\"", harness.LogLines[^1]);
    }

    // ---------- AT-12：备份恢复 ----------

    [Fact]
    public async Task 没有备份时恢复返回NoBackup且零调用()
    {
        using var harness = new DisplayHarness();
        harness.Platform.Backup = null;

        var result = await harness.Service.RestoreLastConfigAsync();

        Assert.False(result.Ok);
        Assert.Equal(DisplayCode.NoBackup, result.Code);
        Assert.Equal(0, harness.Platform.RestoreFromBackupCalls);
    }

    [Fact]
    public async Task 有备份时按快照恢复且路径逐项相等()
    {
        using var harness = new DisplayHarness();
        var backup = DisplayTestData.Backup();
        harness.Platform.Backup = backup;

        var result = await harness.Service.RestoreLastConfigAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, harness.Platform.RestoreFromBackupCalls);

        // 逐项相等必须覆盖 rotation / scaling / scanLineOrdering / refreshRate：
        // 这四项在 path 的 target 信息里而不在 modeInfo 里（395 实测），少了它们
        // "恢复上次配置"会悄悄把旋转与缩放还原成系统默认，而用户看不出差别直到某天屏幕翻了。
        Assert.Equal(backup.Paths, harness.Platform.Backup!.Paths);
        Assert.Equal(1u, harness.Platform.Backup.Paths[0].Rotation);
        Assert.Equal(2u, harness.Platform.Backup.Paths[1].Rotation);
        Assert.Equal(2u, harness.Platform.Backup.Paths[0].Scaling);
        Assert.Equal(1u, harness.Platform.Backup.Paths[1].Scaling);
        Assert.Equal(50, harness.Platform.Backup.Paths[1].RefreshRate.RefreshHz);
    }

    /// <summary>
    /// X1 审核 P1-1 的收敛壳回归：端口实现违反"不抛"契约时（M6x 实机证明这类契约违反真实发生过），
    /// 意外异常必须折成 <see cref="DisplayCode.PlatformUnavailable"/> 而不是穿透到 UI 的定时器/按钮回调。
    /// </summary>
    [Fact]
    public async Task 端口意外异常收敛为PlatformUnavailable而不穿透()
    {
        using var harness = new DisplayHarness();
        harness.Platform.ReadStateException = new InvalidOperationException("boom");

        var result = await harness.Service.ApplyNativeResolutionAsync();

        Assert.Equal(DisplayCode.PlatformUnavailable, result.Code);
        Assert.Contains("ApplyNativeResolutionAsync", result.Message, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", result.Message, StringComparison.Ordinal);
    }

    /// <summary>同上：同步读路径（每秒被 UI 定时器调用）读崩必须折成空态而非抛出。</summary>
    [Fact]
    public void 读状态意外异常收敛为空态而不穿透()
    {
        using var harness = new DisplayHarness();
        harness.Platform.ReadStateException = new InvalidOperationException("boom");

        var state = harness.Service.GetState();

        Assert.Empty(state.AllTargets);
        Assert.Null(state.BuiltIn);
        Assert.Equal(TopologyKind.Unknown, state.Topology);
    }
}
