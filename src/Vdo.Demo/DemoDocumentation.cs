// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Demo;

internal static class DemoDocumentation
{
    private static readonly HashSet<string> Documents = new(StringComparer.Ordinal)
    {
        "demo.md",
        "sql-anchoring.md",
        "threat-model.md",
    };

    internal static byte[]? Read(string document)
    {
        if (!Documents.Contains(document))
        {
            return null;
        }

        using var stream = typeof(DemoDocumentation).Assembly.GetManifestResourceStream("Vdo.Demo.Docs." + document);
        if (stream is null)
        {
            return null;
        }

        using var content = new MemoryStream();
        stream.CopyTo(content);
        return content.ToArray();
    }
}
