using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace OzServerPlugin;

// Loads the copy of Harmony built into this DLL (Harmony.targets), unless another plugin has already
// loaded one: copies of Harmony share what they have patched, but one is enough.
static class HarmonyLoader
{
    const string Name = "0Harmony";
    const string Resource = "OzServerPlugin.0Harmony.dll";

    static readonly object Gate = new();
    static bool _installed;
    static Assembly? _loaded;

    // Before anything that uses Harmony runs. .NET asks only once it has found no 0Harmony itself.
    public static void Install()
    {
        lock (Gate)
        {
            if (_installed)
                return;
            _installed = true;
            AppDomain.CurrentDomain.AssemblyResolve += (_, e) => Resolve(new AssemblyName(e.Name));
        }
    }

    static Assembly? Resolve(AssemblyName wanted)
    {
        if (!string.Equals(wanted.Name, Name, StringComparison.OrdinalIgnoreCase))
            return null;

        lock (Gate)
        {
            // At least the version asked for: an older one may lack what the caller was built against.
            return _loaded ??= AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
            {
                var name = a.GetName();
                return string.Equals(name.Name, Name, StringComparison.OrdinalIgnoreCase) && name.Version >= wanted.Version;
            }) ?? LoadOwn();
        }
    }

    static Assembly? LoadOwn()
    {
        using var stream = typeof(HarmonyLoader).Assembly.GetManifestResourceStream(Resource);
        if (stream == null)
            return null;
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return Assembly.Load(bytes.ToArray());
    }
}
