using System.Reflection;
using Genelife.Api.DTOs;

namespace Genelife.UnitTests.Snapshots;

/// <summary>
/// Shared reflection probe for the snapshot DTOs. A field missing from a delta comparison is
/// never replicated and the failure is invisible to every other test, so each DTO is probed
/// property by property instead of being trusted to a hand-maintained list. An unrecognised
/// property type throws rather than passing, so adding a field of a new type fails loudly.
///
/// The same mechanic — enumerate a shape generically and fail loudly on a value type the probe
/// does not know — is extended to the Marten read models by <see cref="ProjectionGuard"/>; this
/// type owns the shared property/type knowledge.
/// </summary>
internal static class DtoGuard
{
    public static T Clone<T>(T source) where T : new()
    {
        var clone = new T();
        foreach (var property in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            property.SetValue(clone, property.GetValue(source));
        return clone;
    }

    /// <summary>
    /// Names of every property whose value does <em>not</em> change the equality verdict, i.e.
    /// the fields a delta would silently drop.
    /// </summary>
    public static IReadOnlyList<string> IgnoredProperties<T>(T baseline, Func<T, T, bool> equal)
        where T : new()
    {
        var ignored = new List<string>();
        foreach (var property in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var variant = Clone(baseline);
            property.SetValue(variant, Perturb(property.GetValue(variant), property.PropertyType));
            if (equal(baseline, variant))
                ignored.Add(property.Name);
        }

        return ignored;
    }

    /// <summary>
    /// Names of the public instance properties of <typeparamref name="T"/>, ordinal-sorted.
    /// The read-model guards probe a projected shape the same way the DTO guards probe a
    /// comparison: generically, from the type, so a field a producer stops writing is never
    /// silently missed the way a hand-written list would miss it.
    /// </summary>
    public static IReadOnlyList<string> PropertyNames<T>() where T : notnull =>
        typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Throws when <paramref name="type"/> is a property type the probe does not know how to
    /// reason about, mirroring <see cref="Perturb"/>'s fail-loud contract: a new field type must
    /// be taught to the guard rather than being assumed covered.
    /// </summary>
    public static void EnsureProbeable(Type type)
    {
        if (ProbeableTypes.Contains(type))
            return;

        throw new InvalidOperationException(
            $"DtoGuard does not know how to probe {type.Name}. Add it to ProbeableTypes so the new field is actually covered.");
    }

    /// <summary>
    /// Property types the read-model guards can reason about. A read-model field of a type not
    /// listed here throws from <see cref="EnsureProbeable"/> instead of passing unexamined.
    /// </summary>
    private static readonly HashSet<Type> ProbeableTypes =
    [
        typeof(bool),
        typeof(byte), typeof(byte?),
        typeof(int), typeof(int?),
        typeof(long), typeof(long?),
        typeof(float), typeof(float?),
        typeof(double), typeof(decimal), typeof(decimal?),
        typeof(string),
        typeof(Guid), typeof(Guid?),
        typeof(DateTimeOffset), typeof(DateTimeOffset?),
        typeof(ulong), typeof(ulong?),
        typeof(HashSet<long>), typeof(List<long>)
    ];

    private static object? Perturb(object? value, Type type)
    {
        if (type == typeof(string)) return (string?)value + "x";
        if (type == typeof(int)) return (int)value! + 1;
        if (type == typeof(float)) return (float)value! + 1f;
        if (type == typeof(decimal)) return (decimal)value! + 1m;
        if (type == typeof(bool)) return !(bool)value!;
        if (type == typeof(ulong)) return (ulong)value! + 1UL;
        if (type == typeof(ulong?)) return value is ulong id ? id + 1UL : 1UL;
        // GLF-72: money fields became nullable so an ABSENT value is expressible on the wire. A nullable
        // field must still be probed — otherwise "the money field participates in equality" is untested
        // exactly where the redaction depends on it. A null baseline perturbs to a value, and a value to
        // value + 1, so both states are distinguishable.
        if (type == typeof(decimal?)) return value is decimal amount ? amount + 1m : 1m;
        if (type == typeof(AppearanceDto)) return new AppearanceDto { SkinTone = 99, AppearanceVersion = 2 };

        throw new InvalidOperationException(
            $"DtoGuard has no perturbation for {type.Name}. Add one so the new field is actually probed.");
    }
}