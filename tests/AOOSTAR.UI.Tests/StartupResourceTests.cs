using System.Runtime.ExceptionServices;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Localization;
using Xunit;

namespace AOOSTAR.UI.Tests;

public sealed class StartupResourceTests
{
    [Theory]
    [InlineData("es")]
    [InlineData("es-ES")]
    [InlineData("ES_mx")]
    [InlineData("es-419")]
    [InlineData("es-AR")]
    public void SpanishLocalesUseTheSameDictionary(string tag)
    {
        Assert.Equal("es", LocalizationLanguage.Normalize(tag));
        Assert.Contains("es", LocalizationLanguage.Supported);
    }

    [Fact]
    public void SpanishPreferenceSurvivesRestart()
    {
        string path = System.IO.Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(path, "{}");
            new JsonFileUiPreferencesStore(path).SaveLanguage("es");
            Assert.Equal("es", new JsonFileUiPreferencesStore(path).ReadLanguage());
        }
        finally { System.IO.File.Delete(path); }
    }

    [Fact]
    public void AllCompiledLanguageDictionariesLoadBeforeInstallerHandshake()
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                // Register WPF's pack URI handler in the test host without opening a window.
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(System.Windows.Application).TypeHandle);
                ResourceDictionaryLocalizer.ValidateResources();
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
