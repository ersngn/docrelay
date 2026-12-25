namespace DocRelay.ArchitectureTests.ModuleRules;

/// <summary>
/// ARCH-C8: the rules see every production assembly, and nothing unknown lies beside them. Without that a rule could pass because it saw nothing.
/// </summary>
internal static class ScanRules
{
    /// <param name="read">The names of the assemblies that were read.</param>
    /// <param name="sources">The projects under <c>src</c>.</param>
    /// <param name="beside">The names of all <c>DocRelay.*.dll</c> files in the output of the tests.</param>
    /// <param name="tests">The projects under <c>tests</c>.</param>
    public static List<string> Violations(IEnumerable<string> read, IEnumerable<string> sources, IEnumerable<string> beside, IEnumerable<string> tests)
    {
        var (seen, source) = (read.ToHashSet(StringComparer.Ordinal), sources.ToHashSet(StringComparer.Ordinal));
        return
        [
            .. source.Except(seen).Order(StringComparer.Ordinal).Select(static n => $"{n} was not read"),
            .. seen.Except(source).Order(StringComparer.Ordinal).Select(static n => $"{n} was read, but is no project under src"),
            .. beside.Except(source, StringComparer.Ordinal).Except(tests, StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(static n => $"{n}.dll belongs to no project"),
        ];
    }
}
