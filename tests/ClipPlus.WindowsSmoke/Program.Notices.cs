using ClipPlus;

internal static partial class Program
{
    private static void VerifyNotices()
    {
        var notices = ThirdPartyNotices.Read();
        var assembly = typeof(ThirdPartyNotices).Assembly;
        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("ClipPlus.Notices.", StringComparison.Ordinal)).ToArray();
        Check(resources.Contains("ClipPlus.Notices.index.txt"), "embedded dependency notice index");
        foreach (var name in resources.Concat(new[] { "ClipPlus.License.MPL-2.0.txt" }))
        {
            using var stream = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException("Missing embedded notice: " + name);
            using var reader = new System.IO.StreamReader(stream);
            var expected = reader.ReadToEnd();
            Check(!string.IsNullOrWhiteSpace(expected) && notices.Contains(expected),
                "complete readable embedded notice: " + name);
        }
        // Preserve attribution and license-body coverage, without pinning a
        // dependency version that is already validated against the inventory.
        Check(notices.Contains("Apache License") && notices.Contains("Simon Cropp") &&
              notices.Contains("Microsoft Open Technologies, Inc.") &&
              notices.Contains("Inno Setup License") &&
              notices.Contains("Mozilla Public License Version 2.0") &&
              notices.Contains("ClipPlus first-party license (MPL-2.0)") &&
              notices.Contains("https://github.com/AChWorks/clipplus/releases"),
            "readable project license, third-party attributions and corresponding source location");
    }
}
