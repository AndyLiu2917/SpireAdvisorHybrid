using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo("sts2")]
[assembly: InternalsVisibleTo("SpireAdvisorHybrid")]
[assembly: InternalsVisibleTo("SpireAdvisorHybrid.Tests")]

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute : Attribute
    {
        public string AssemblyName { get; }

        public IgnoresAccessChecksToAttribute(string assemblyName)
        {
            AssemblyName = assemblyName;
        }
    }
}
