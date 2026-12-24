using System.Windows.Controls;

namespace AOOSTAR.UI.Views.Pages;

/// <summary>存储页（各分区容量/剩余、读写速率、温度）。</summary>
/// <remarks>分区按服务端的通道号对齐（容量/剩余/速率/温度同一个 N），避免跨盘错位。</remarks>
public partial class StoragePage : UserControl
{
    /// <summary>构造。</summary>
    public StoragePage() => InitializeComponent();
}
