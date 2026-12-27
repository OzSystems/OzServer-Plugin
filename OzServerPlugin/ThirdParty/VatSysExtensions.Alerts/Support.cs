// OzServer: what the library takes from NuGet packages upstream, so that the plugin stays one DLL.

namespace VatSysExtensions.Alerts
{
    /// <summary>In place of Microsoft.Extensions.Logging.ILogger.</summary>
    interface ILogger
    {
        void LogInformation(string message, params object?[] args);
        void LogWarning(string message, params object?[] args);
        void LogWarning(Exception exception, string message, params object?[] args);
        void LogError(Exception exception, string message, params object?[] args);
    }
}

// The compiler looks for these by name; .NET Framework has none of them.
namespace System.Runtime.CompilerServices
{
    static class IsExternalInit { }

    [AttributeUsage(AttributeTargets.All)]
    sealed class RequiredMemberAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
    sealed class CompilerFeatureRequiredAttribute(string featureName) : Attribute
    {
        public string FeatureName { get; } = featureName;
    }
}

namespace System.Diagnostics.CodeAnalysis
{
    [AttributeUsage(AttributeTargets.Constructor)]
    sealed class SetsRequiredMembersAttribute : Attribute { }
}
