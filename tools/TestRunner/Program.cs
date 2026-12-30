// 最简 xunit 运行器：绕开 vstest testhost（沙箱下 testhost 起不来，Win32 error 5）。
// 用反射直接实例化测试类并调用 [Fact] / [Theory] / [InlineData] / [MemberData]。
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;
using Xunit.Abstractions;

internal sealed class NullOutput : ITestOutputHelper
{
    public void WriteLine(string message) { }
    public void WriteLine(string format, params object[] args) { }
}

internal static class Program
{
    private sealed class Case
    {
        public required string Name;
        public required MethodInfo Method;
        public required object?[] Args;
    }

    private static int Main(string[] args)
    {
        var asmPath = args.Length > 0 ? args[0] : "Sillshot.Core.Tests.dll";
        var asm = Assembly.LoadFrom(asmPath);
        var output = new NullOutput();

        var cases = new List<Case>();
        foreach (var type in asm.GetTypes())
        {
            if (!type.IsClass || type.IsAbstract || type.IsGenericTypeDefinition) continue;
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
            foreach (var m in methods)
            {
                var fact = m.GetCustomAttribute<FactAttribute>();
                var theory = m.GetCustomAttribute<TheoryAttribute>();
                if (fact is null && theory is null) continue;

                if (fact is not null && fact.Skip is not null) continue;
                if (theory is not null && theory.Skip is not null) continue;

                // ⚠ TheoryAttribute 继承自 FactAttribute，所以 [Theory] 方法也会命中
                // `fact is not null`。必须先判 Theory，否则参数一个都传不进去，
                // 全部退化成「用默认值调用」，表现成一堆 Expected: 0 的假失败。
                if (theory is null)
                {
                    cases.Add(new Case
                    {
                        Name = $"{type.Name}.{m.Name}",
                        Method = m,
                        Args = BuildArgs(m, Array.Empty<object?>()),
                    });
                    continue;
                }

                // Theory：展开 InlineData / MemberData / ClassData
                var inline = m.GetCustomAttributes<InlineDataAttribute>().ToList();
                var member = m.GetCustomAttributes<MemberDataAttribute>().ToList();
                var classData = m.GetCustomAttributes<ClassDataAttribute>().ToList();
                var expanded = 0;

                foreach (var inl in inline)
                {
                    expanded++;
                    // 直接用 Data 属性：GetData(MethodInfo) 在某些 xunit 版本下
                    // 对 [Theory] 返回空，导致参数回落到默认值（0/null），
                    // 表现为「Expected: 0」这类假失败。
                    var row = GetInlineRow(inl, m);
                    cases.Add(new Case
                    {
                        Name = $"{type.Name}.{m.Name}[{expanded}]",
                        Method = m,
                        Args = BuildArgs(m, row),
                    });
                }
                foreach (var mem in member)
                {
                    foreach (var row in ResolveMemberData(type, mem))
                    {
                        expanded++;
                        cases.Add(new Case
                        {
                            Name = $"{type.Name}.{m.Name}[{expanded}]",
                            Method = m,
                            Args = BuildArgs(m, row),
                        });
                    }
                }
                foreach (var cd in classData)
                {
                    foreach (var row in ResolveClassData(cd))
                    {
                        expanded++;
                        cases.Add(new Case
                        {
                            Name = $"{type.Name}.{m.Name}[{expanded}]",
                            Method = m,
                            Args = BuildArgs(m, row),
                        });
                    }
                }
                if (expanded == 0)
                {
                    // 没有数据的 Theory（例如只是理论定义）跳过
                    continue;
                }
            }
        }

        int passed = 0, failed = 0;
        var failures = new List<string>();

        foreach (var c in cases)
        {
            object? instance = null;
            try
            {
                if (!c.Method.IsStatic)
                {
                    instance = CreateInstance(c.Method.DeclaringType!, output);
                    if (instance is null)
                    {
                        failures.Add($"{c.Name}: 无法构造测试类");
                        failed++;
                        continue;
                    }
                }

                if (c.Method.Invoke(instance, c.Args) is System.Threading.Tasks.Task task) task.GetAwaiter().GetResult();
                passed++;
            }
            catch (TargetInvocationException tie)
            {
                var ex = tie.InnerException ?? tie;
                failures.Add($"{c.Name}: {ex.GetType().Name}: {Truncate(ex.Message)}");
                failed++;
            }
            catch (Exception ex)
            {
                failures.Add($"{c.Name}: {ex.GetType().Name}: {Truncate(ex.Message)}");
                failed++;
            }
            finally
            {
                if (instance is IDisposable d) { try { d.Dispose(); } catch { } }
            }
        }

        Console.WriteLine("=== 运行结果 ===");
        Console.WriteLine($"用例总数: {cases.Count}");
        Console.WriteLine($"通过: {passed}");
        Console.WriteLine($"失败: {failed}");
        if (failures.Count > 0)
        {
            Console.WriteLine("--- 失败详情 ---");
            foreach (var f in failures.Take(40)) Console.WriteLine("  " + f);
            if (failures.Count > 40) Console.WriteLine($"  ... 还有 {failures.Count - 40} 条");
        }
        return failed == 0 ? 0 : 1;
    }

    private static string Truncate(string s)
        => s.Length <= 200 ? s.Replace("\n", " ") : s[..200].Replace("\n", " ") + "…";

    private static object? CreateInstance(Type t, ITestOutputHelper output)
    {
        // 优先无参
        var ctor = t.GetConstructor(Type.EmptyTypes);
        if (ctor is not null) return ctor.Invoke(null);

        // 退到只吃 ITestOutputHelper 的构造函数
        ctor = t.GetConstructor(new[] { typeof(ITestOutputHelper) });
        if (ctor is not null) return ctor.Invoke(new object[] { output });

        throw new InvalidOperationException($"测试类 {t.Name} 没有可用的构造函数");
    }

    /// <summary>按方法签名对齐参数：ITestOutputHelper 位置注入 NullOutput。</summary>
    private static object?[] BuildArgs(MethodInfo m, object?[] raw)
    {
        var ps = m.GetParameters();
        if (ps.Length == 0) return Array.Empty<object?>();

        var result = new object?[ps.Length];
        var ri = 0;
        for (var i = 0; i < ps.Length; i++)
        {
            if (ps[i].ParameterType == typeof(ITestOutputHelper))
            {
                result[i] = null;   // 由运行器注入
                continue;
            }
            result[i] = ri < raw.Length ? raw[ri] : DefaultOf(ps[i].ParameterType);
            ri++;
        }
        return result;
    }

    private static object? DefaultOf(Type t) => t.IsValueType ? Activator.CreateInstance(t) : null;

    /// <summary>
    /// 取 [InlineData] 的一行参数。
    ///
    /// xunit 2.9 的 InlineDataAttribute 把参数存在私有字段里（不同小版本字段名不同），
    /// 而 <c>GetData(MethodInfo)</c> 对部分情况返回空集合——运行器就会退到
    /// 「用默认值填参数」，表现成一堆 Expected: 0 / Expected: null 的假失败。
    /// 所以这里把所有实例字段都扫一遍，取第一个 object[] 类型的。
    /// </summary>
    private static object?[] GetInlineRow(InlineDataAttribute attr, MethodInfo m)
    {
        // 沿继承链扫：InlineDataAttribute 本身可能没有字段，
        // 数据实际存在基类 DataAttribute 的私有字段里。
        for (var t = attr.GetType(); t is not null; t = t.BaseType)
        {
            foreach (var f in t.GetFields(
                         BindingFlags.NonPublic | BindingFlags.Public |
                         BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                object? v;
                try { v = f.GetValue(attr); }
                catch { continue; }

                if (v is object?[] arr && arr.Length > 0) return arr;
            }
        }

        // 兜底：走官方 API
        try
        {
            var viaApi = attr.GetData(m).FirstOrDefault();
            if (viaApi is not null) return viaApi.ToArray();
        }
        catch { }

        return Array.Empty<object?>();
    }

    /// <summary>展开 [ClassData]：实例化 Data 类并枚举。</summary>
    private static IEnumerable<object?[]> ResolveClassData(ClassDataAttribute attr)
    {
        object? instance;
        try { instance = Activator.CreateInstance(attr.Class); }
        catch { yield break; }
        if (instance is not IEnumerable en) yield break;

        foreach (var row in en)
        {
            if (row is object?[] arr) yield return arr;
            else if (row is IEnumerable<object?> gen) yield return gen.ToArray();
            else if (row is ITuple tup)
            {
                var a = new object?[tup.Length];
                for (var i = 0; i < tup.Length; i++) a[i] = tup[i];
                yield return a;
            }
            else yield return new object?[] { row };
        }
    }

    private static IEnumerable<object?[]> ResolveMemberData(Type testType, MemberDataAttribute attr)
    {
        var memberName = attr.MemberName;
        var memberType = attr.MemberType ?? testType;

        var prop = memberType.GetProperty(memberName,
            BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
        object? value = null;
        if (prop is not null)
        {
            value = prop.GetValue(null);
        }
        else
        {
            var fld = memberType.GetField(memberName,
                BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
            if (fld is not null) value = fld.GetValue(null);
        }

        if (value is not IEnumerable en) yield break;
        foreach (var row in en)
        {
            if (row is object?[] arr) yield return arr;
            else if (row is IEnumerable<object?> gen) yield return gen.ToArray();
            else if (row is ITuple tup)
            {
                var a = new object?[tup.Length];
                for (var i = 0; i < tup.Length; i++) a[i] = tup[i];
                yield return a;
            }
            else yield return new object?[] { row };
        }
    }
}
