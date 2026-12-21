using System.Runtime.CompilerServices;
using UniGetUI.Core.Tools;

namespace UniGetUI.Extensions.AgentSkills.Tests;

internal static class TestAssemblySetup
{
    // The translator is static and otherwise picks the language from the PreferredLanguage setting
    // or the display language, so the first test to touch it would decide the language of every
    // assertion in the run. Pin English once, before any test runs.
    [ModuleInitializer]
    internal static void Initialize() => CoreTools.ReloadLanguageEngineInstance("en");
}
