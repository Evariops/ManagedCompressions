using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// A library's public API, a line per member, held to the file <c>PublicApi.txt</c> beside its tests: a change of it
/// shows in the pull request, whether or not it breaks a caller. Packing compares it with the last release's,
/// but lets through the default value of a parameter, the value of a constant, and what the last release did
/// not have. With <c>MANAGEDCOMPRESSIONS_WRITE_API=1</c>, the test writes the file. Linked into each
/// library's tests.
/// </summary>
internal static class PublicApi
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    public static void Check(Assembly library, [CallerFilePath] string testFile = "")
    {
        string actual = Describe(library);
        if (Environment.GetEnvironmentVariable("MANAGEDCOMPRESSIONS_WRITE_API") == "1")
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(testFile)!, "PublicApi.txt"), actual);
            return;
        }

        using Stream resource = typeof(PublicApi).Assembly.GetManifestResourceStream("PublicApi.txt")!;
        string expected = new StreamReader(resource).ReadToEnd().ReplaceLineEndings("\n");
        string[] before = expected.Split('\n');
        string[] after = actual.Split('\n');
        Assert.True(expected == actual,
            $"The public API of {library.GetName().Name} is not PublicApi.txt's. If it is meant, run this test with MANAGEDCOMPRESSIONS_WRITE_API=1 and commit the file.\n" +
            string.Concat(before.Except(after).Select(static line => $"- {line}\n")) + string.Concat(after.Except(before).Select(static line => $"+ {line}\n")));
    }

    private static string Describe(Assembly library)
    {
        var text = new StringBuilder();
        foreach (Type type in library.GetExportedTypes().OrderBy(static type => type.FullName, StringComparer.Ordinal))
        {
            text.Append(Marks(type)).Append(Kind(type)).Append(' ').Append(Name(type));
            IEnumerable<Type> bases = type.BaseType is { } parent && parent != typeof(object) && parent != typeof(ValueType) && parent != typeof(Enum) ? [parent] : [];
            string[] above = [.. bases.Concat(type.IsEnum ? [Enum.GetUnderlyingType(type)] : type.GetInterfaces().Where(static face => face.IsPublic)).Select(Name).OrderBy(static name => name, StringComparer.Ordinal)];
            text.Append(above.Length > 0 ? " : " + string.Join(", ", above) : "").Append('\n');
            foreach (string member in type.GetMembers(Declared).Select(member => Member(type, member)).OfType<string>().OrderBy(static line => line, StringComparer.Ordinal))
            {
                text.Append("    ").Append(member).Append('\n');
            }
        }

        return text.ToString();
    }

    private static string? Member(Type type, MemberInfo member) => member switch
    {
        FieldInfo { IsSpecialName: false } field when type.IsEnum => $"{Marks(field)}{field.Name} = {Value(field.GetRawConstantValue())}",
        FieldInfo { IsSpecialName: false } field when Seen(field.IsPublic, field.IsFamily, field.IsFamilyOrAssembly) =>
            $"{Marks(field)}{(field.IsLiteral ? "const " : field.IsStatic ? "static " : "")}{(field.IsInitOnly ? "readonly " : "")}{Name(field.FieldType)} {field.Name}{(field.IsLiteral ? " = " + Value(field.GetRawConstantValue()) : "")}",
        ConstructorInfo { IsStatic: false } constructor when Seen(constructor) => $"{Marks(constructor)}{Access(constructor)}.ctor({Parameters(constructor)})",
        MethodInfo method when Seen(method) && (!method.IsSpecialName || method.Name.StartsWith("op_", StringComparison.Ordinal)) =>
            $"{Marks(method)}{Access(method)}{Name(method.ReturnType)} {method.Name}{(method.IsGenericMethod ? $"<{string.Join(", ", method.GetGenericArguments().Select(Name))}>" : "")}({Parameters(method)})",
        PropertyInfo property when property.GetAccessors(nonPublic: true).Any(Seen) =>
            $"{Marks(property)}{Access(property.GetAccessors(nonPublic: true).First(Seen))}{Name(property.PropertyType)} {property.Name}{(property.GetIndexParameters().Length > 0 ? "[]" : "")} {{{Accessor(property.GetMethod, "get")}{Accessor(property.SetMethod, "set")} }}",
        EventInfo { AddMethod: { } add } raised when Seen(add) => $"{Marks(raised)}event {Name(raised.EventHandlerType!)} {raised.Name}",
        _ => null,
    };

    private static bool Seen(bool isPublic, bool isProtected, bool isProtectedInternal) => isPublic || isProtected || isProtectedInternal;

    private static bool Seen(MethodBase method) => Seen(method.IsPublic, method.IsFamily, method.IsFamilyOrAssembly);

    private static string Access(MethodBase method) =>
        (method.IsPublic ? "" : "protected ") + (method.IsStatic ? "static " : method is MethodInfo { IsVirtual: true, IsFinal: false } own ? own.GetBaseDefinition() != own ? "override " : "virtual " : "");

    private static string Accessor(MethodInfo? accessor, string name) => accessor is null || !Seen(accessor)
        ? ""
        : $" {(accessor.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)) ? "init" : name)};";

    private static string Parameters(MethodBase method) => string.Join(", ", method.GetParameters().Select(static parameter =>
        (parameter.IsOut ? "out " : parameter.ParameterType.IsByRef ? parameter.IsIn ? "in " : "ref " : "") +
        $"{Name(parameter.ParameterType)} {parameter.Name}{(parameter.HasDefaultValue ? " = " + Value(parameter.RawDefaultValue) : "")}"));

    private static string Kind(Type type) =>
        type.IsEnum ? "enum" : type.IsInterface ? "interface" : type.IsValueType ? "struct" : type.IsAbstract && type.IsSealed ? "static class" : type.IsAbstract ? "abstract class" : type.IsSealed ? "sealed class" : "class";

    /// <summary>The attributes a caller's compiler heeds.</summary>
    private static string Marks(MemberInfo member) => string.Concat(member.GetCustomAttributesData()
        .Select(static data => data.AttributeType.Name)
        .Where(static name => name is "ObsoleteAttribute" or "ExperimentalAttribute" or "FlagsAttribute")
        .Order(StringComparer.Ordinal)
        .Select(static name => $"[{name[..^"Attribute".Length]}] "));

    private static string Value(object? value) => value switch
    {
        null => "null",
        string s => $"\"{s}\"",
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()!,
    };

    private static string Name(Type type)
    {
        if (type.HasElementType)
        {
            return Name(type.GetElementType()!) + (type.IsArray ? "[]" : type.IsPointer ? "*" : "");
        }

        if (type.IsGenericType)
        {
            return Nullable.GetUnderlyingType(type) is { } value ? Name(value) + "?" : $"{type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)]}<{string.Join(", ", type.GetGenericArguments().Select(Name))}>";
        }

        return type.IsNested && !type.IsGenericParameter ? $"{Name(type.DeclaringType!)}.{type.Name}" : type.Name;
    }
}
