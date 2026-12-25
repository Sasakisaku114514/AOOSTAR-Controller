using System.Runtime.ExceptionServices;
using AOOSTAR.UI.Services.Localization;
using Xunit;

namespace AOOSTAR.UI.Tests;

public sealed class StartupResourceTests
{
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
