using System.Runtime.CompilerServices;
using System.Windows;

// 导航用例要读 MainWindow.CreatePages 的页签字典（断言七个页签全部可达，M10-3 起）。
// 只开放给测试程序集：产品代码不受影响，也不把导航表变成公开契约。
[assembly: InternalsVisibleTo("AOOSTAR.UI.Tests")]
[assembly: InternalsVisibleTo("PlatformSmoke")]

[assembly:ThemeInfo(
    ResourceDictionaryLocation.None,            //where theme specific resource dictionaries are located
                                                //(used if a resource is not found in the page,
                                                // or application resource dictionaries)
    ResourceDictionaryLocation.SourceAssembly   //where the generic resource dictionary is located
                                                //(used if a resource is not found in the page,
                                                // app, or any theme specific resource dictionaries)
)]
