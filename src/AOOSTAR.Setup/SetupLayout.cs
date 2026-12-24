namespace AOOSTAR.Setup;

/// <summary>安装器的客户区几何。传入已测量的文字尺寸，所有坐标均为物理像素。</summary>
internal sealed class SetupLayout
{
    public const int Width = 648;
    public const int Sidebar = 184;
    public const int Margin = 32;
    public int RailW, ContentX, ContentW;
    public int CardLeft, CardRight, CardTop, CardBottom;
    public const int FormGap = 18;
    public const int MinFooterLanguageWidth = 160;
    public const int FooterHeight = 44;
    public const int FooterMargin = 24;
    public const int HeaderIcon = 34;
    public const int HeaderMarkWidth = 29;
    public int IconSize, MarkX, MarkWidth;
    public int ClientW, ClientH, TitleX, TitleY, TitleW, TitleH, DividerY;
    public int IconY, VersionX, VersionY, VersionW, VersionH, CloseX, CloseY, CloseSize;
    public int LabelY, LabelH, EditY, EditH, BrowseX, BrowseW;
    public int ProfileLabelY, ProfileY, ProfileH, ProfileLabelX, ProfileLabelW, ModelButtonX, ModelButtonW;
    public int LangLabelX, LangLabelW, LangButtonX, LangButtonW, LangRowButtonX;
    public int HintY, HintH, ErrY, ErrH, ChkY, ChkH, ChkAutoY;
    public int DetailY, DetailH, ProgY, ProgH;
    public int BtnY, BtnH, PrimaryX, SecondaryX, PrimaryW, SecondaryW, OpenLogX;
    public int BibiX, BibiY, BibiW;

    public SetupLayout(double scale, int title, int body, int small, int hint, int check, bool uninstall, bool? succeeded = null, bool sidebar = true)
    {
        int P(int dip) => (int)Math.Round(dip * scale);
        RailW = sidebar ? P(Sidebar) : 0;
        int inset = ContentX = RailW + P(Margin);
        ClientW = RailW + P(Width);
        int right = ClientW - P(Margin);
        ContentW = right - inset;
        CardLeft = RailW + P(14);
        CardRight = ClientW - P(14);
        // 整条标题栏都可拖动，关闭键保留独立的鼠标和键盘操作区域。
        DividerY = Math.Max(P(76), title + P(32));
        IconSize = P(HeaderIcon);
        MarkWidth = P(HeaderMarkWidth);
        MarkX = P(Margin) + (IconSize - MarkWidth) / 2;
        IconY = (DividerY - IconSize) / 2;
        TitleX = sidebar ? inset : inset + P(HeaderIcon + 14);
        TitleH = title;
        CardTop = DividerY;
        TitleY = (DividerY - title) / 2;
        CloseSize = P(40);
        CloseY = (DividerY - CloseSize) / 2;
        CloseX = ClientW - CloseY - CloseSize;
        VersionW = P(162);
        VersionH = small;
        VersionX = CloseX - P(12) - VersionW;
        VersionY = (DividerY - small) / 2;
        TitleW = VersionX - P(12) - TitleX;

        LabelY = DividerY + P(20);
        LabelH = body;
        EditY = LabelY + LabelH + P(8);
        EditH = P(42);
        BrowseW = P(132);
        BrowseX = right - BrowseW;

        // 型号和语言等宽分列。标签与下拉框不再和路径标签共用同一个矩形。
        ProfileLabelY = EditY + EditH + P(FormGap);
        ProfileY = ProfileLabelY + body + P(8);
        ProfileH = P(40);
        ProfileLabelX = ModelButtonX = inset;
        ProfileLabelW = ModelButtonW = (right - inset - P(FormGap)) / 2;
        LangLabelX = LangButtonX = inset + ModelButtonW + P(FormGap);
        LangLabelW = LangButtonW = right - LangButtonX;
        HintY = ProfileY + ProfileH + P(12);
        HintH = hint;
        ChkH = check + P(12);
        ChkY = HintY + hint + P(6);
        ChkAutoY = ChkY + ChkH + P(4);
        ErrY = ChkAutoY + ChkH + P(4);
        ErrH = small * 2 + P(4);

        PrimaryW = P(172);
        SecondaryW = P(138);
        PrimaryX = right - PrimaryW;
        SecondaryX = OpenLogX = PrimaryX - P(12) - SecondaryW;
        LangRowButtonX = inset;
        BtnH = P(FooterHeight);
        DetailY = DividerY + P(22);

        // 卸载确认页为进度图标和阶段说明保留足够高度。
        // 无论哪种语言，详情和保留数据复选框均不会覆盖底栏。
        int bodyBottom = uninstall
            ? Math.Max(DetailY + P(112), DetailY + body + P(24) + ChkH)
            : Math.Max(ErrY + ErrH, DetailY + P(212));
        // 收起表单后保留可滚动的诊断区，卸载成功显示原安装路径。
        if (succeeded.HasValue)
            bodyBottom = DetailY + P(succeeded.Value ? 160 : 176);
        if (uninstall && succeeded == true) bodyBottom = DetailY + body + P(42);
        BtnY = Math.Max(bodyBottom + P(34), sidebar ? P(210) : 0);
        CardBottom = BtnY - P(17);
        ClientH = BtnY + BtnH + P(FooterMargin);
        DetailH = uninstall && succeeded == true ? 0
            : bodyBottom - DetailY - (uninstall || succeeded == false ? 0 : P(40));
        ProgH = P(10);
        ProgY = BtnY + (BtnH - ProgH) / 2;
        BibiW = SecondaryW;
        BibiX = right - BibiW;
        BibiY = bodyBottom - P(30);
    }

    // 安装结果页的语言选择和两个操作按钮共享底栏。
    public int FooterLanguageWidth => Math.Min(LangButtonW, SecondaryX - LangRowButtonX - (PrimaryX - SecondaryX - SecondaryW));

    public bool IsCaption(int x, int y) =>
        x >= 0 && x < ClientW && y >= 0 && y < DividerY &&
        !(x >= CloseX && x < CloseX + CloseSize && y >= CloseY && y < CloseY + CloseSize);

    public bool EnsureErrorHeight(int needed)
    {
        if (needed <= ErrH) return false;
        int delta = needed - ErrH;
        ErrH = needed;
        CardBottom += delta;
        BtnY += delta;
        ProgY += delta;
        ClientH += delta;
        return true;
    }

    public const int PopupRows = 8;

    public static int PopupStart(int start, int focus, int count)
    {
        if (focus >= 0)
            start = Math.Clamp(start, focus - PopupRows + 1, focus);
        return Math.Clamp(start, 0, Math.Max(0, count - PopupRows));
    }

    public static int PopupHit(int y, int rowHeight, int start, int count)
    {
        if (y < 0 || rowHeight <= 0 || y / rowHeight >= PopupRows) return -1;
        int result = start + y / rowHeight;
        return result < count ? result : -1;
    }

    public static int PopupTop(int top, int bottom, int height, int workTop, int workBottom)
    {
        if (bottom + height <= workBottom) return Math.Max(workTop, bottom);
        return Math.Max(workTop, Math.Min(top - height, workBottom - height));
    }
}
