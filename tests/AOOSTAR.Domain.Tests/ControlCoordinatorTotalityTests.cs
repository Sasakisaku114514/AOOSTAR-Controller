using System.Reflection;

namespace AOOSTAR.Domain.Tests;

/// <summary>
/// 总函数性（SDS §3.6）：<see cref="ControlCoordinator.Handle"/> 对
/// 「3 状态 × 10 事件」全组合都有确定返回值，<b>永不抛异常</b>（含 null 事件）。
/// </summary>
public sealed class ControlCoordinatorTotalityTests
{
    /// <summary>反射枚举全部 <see cref="ControlEvent"/> 派生类型（不依赖手写清单，新增事件自动纳入）。</summary>
    public static TheoryData<string> EventTypeNames
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var type in EventTypes())
            {
                data.Add(type.FullName!);
            }

            return data;
        }
    }

    [Fact]
    public void 事件派生类型共十个_且全部可在任意状态下安全处理()
    {
        var types = EventTypes();
        Assert.Equal(10, types.Length);

        foreach (var type in types)
        {
            var evt = CreateInstance(type);

            foreach (var state in AllStates())
            {
                foreach (var context in AllContexts())
                {
                    var coordinator = TestData.CoordinatorIn(state);
                    var change = coordinator.Handle(evt, context);

                    Assert.Equal(state, change.From);
                    Assert.Equal(coordinator.State, change.To);
                    Assert.False(string.IsNullOrEmpty(change.Reason));

                    // I4：任何组合都不得落到「未实现」分支。
                    Assert.DoesNotContain(change.Reason, ReasonWhitelist.Forbidden);
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(EventTypeNames))]
    public void 单个事件类型_对三状态均不抛异常(string typeName)
    {
        var type = EventTypes().Single(t => t.FullName == typeName);
        var evt = CreateInstance(type);

        foreach (var state in AllStates())
        {
            var good = TestData.CoordinatorIn(state);
            var change = good.Handle(evt, TestData.GoodContext);

            var bad = TestData.CoordinatorIn(state);
            var rejected = bad.Handle(evt, TestData.BadContext);

            Assert.Equal(state, change.From);
            Assert.Equal(state, rejected.From);
            Assert.False(string.IsNullOrEmpty(rejected.Reason));
            Assert.DoesNotContain(change.Reason, ReasonWhitelist.Forbidden);
            Assert.DoesNotContain(rejected.Reason, ReasonWhitelist.Forbidden);
        }
    }

    [Fact]
    public void 三十个组合全部有定义_且Reason不在禁用集合()
    {
        var visited = new List<string>();

        foreach (var state in AllStates())
        {
            foreach (var kind in Enum.GetValues<EventKind>())
            {
                var coordinator = TestData.CoordinatorIn(state);
                var change = coordinator.Handle(TestData.Create(kind), TestData.GoodContext);

                Assert.Equal(state, change.From);
                Assert.False(string.IsNullOrEmpty(change.Reason));

                // 变异实验：把某个事件的 case 删掉、落到 default，这里必须红。
                Assert.DoesNotContain(change.Reason, ReasonWhitelist.Forbidden);
                Assert.Contains(change.Reason, ReasonWhitelist.All);

                visited.Add($"{state}/{kind}");
            }
        }

        Assert.Equal(30, visited.Count);
        Assert.Equal(30, visited.Distinct().Count());
    }

    [Fact]
    public void null事件_返回无变化且不抛异常()
    {
        var coordinator = new ControlCoordinator();

        var change = coordinator.Handle(null!, TestData.GoodContext);

        Assert.Equal(ControlState.Auto, change.From);
        Assert.Equal(ControlState.Auto, change.To);
        Assert.Equal(0L, change.Version);
        Assert.Equal("null-event", change.Reason);
        Assert.Null(change.Trigger);
        Assert.False(change.RequiresFallback);
    }

    [Fact]
    public void null事件_在任意状态下都不改变状态与版本()
    {
        foreach (var state in AllStates())
        {
            var coordinator = TestData.CoordinatorIn(state);
            var versionBefore = coordinator.Version;

            var change = coordinator.Handle(null!, TestData.BadContext);

            Assert.Equal(state, change.To);
            Assert.Equal(versionBefore, change.Version);
            Assert.Equal("null-event", change.Reason);
        }
    }

    [Fact]
    public void 反复投递同一事件_不会抛异常且版本只在迁移时增长()
    {
        foreach (var kind in Enum.GetValues<EventKind>())
        {
            var coordinator = new ControlCoordinator();
            for (var i = 0; i < 50; i++)
            {
                coordinator.Handle(TestData.Create(kind), TestData.BadContext);
            }

            Assert.True(coordinator.Version <= 1);
        }
    }

    private static ControlState[] AllStates() =>
        new[] { ControlState.Auto, ControlState.Manual, ControlState.Locked };

    private static ControlContext[] AllContexts() =>
        new[]
        {
            ControlContext.AllValid,
            TestData.BadContext,
            new ControlContext(CriticalTempsValid: true, LeaseHeld: false, CapabilitySupported: true),
            new ControlContext(CriticalTempsValid: false, LeaseHeld: true, CapabilitySupported: true),
            new ControlContext(CriticalTempsValid: true, LeaseHeld: true, CapabilitySupported: false),
        };

    private static Type[] EventTypes() =>
        typeof(ControlEvent).Assembly
            .GetTypes()
            .Where(t => typeof(ControlEvent).IsAssignableFrom(t) && !t.IsAbstract)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToArray();

    /// <summary>按构造函数签名自动造实例，避免手写清单漏掉新事件。</summary>
    private static ControlEvent CreateInstance(Type type)
    {
        var constructor = Assert.Single(type.GetConstructors());
        var arguments = constructor.GetParameters().Select(parameter =>
        {
            if (parameter.ParameterType == typeof(DateTimeOffset))
            {
                return (object)TestData.At;
            }

            if (parameter.ParameterType == typeof(bool))
            {
                return true;
            }

            if (parameter.ParameterType == typeof(IReadOnlyList<SensorId>))
            {
                return new[] { new SensorId("cpu.temperature.package") };
            }

            throw new InvalidOperationException($"未知构造参数：{type.Name}.{parameter.Name}");
        }).ToArray();

        return (ControlEvent)constructor.Invoke(arguments);
    }
}
