using Metrics = AOOSTAR.Setup.SetupLayout;

namespace AOOSTAR.Setup;

internal static partial class Program
{
    private sealed partial class SetupUi
    {
        private const int IdAgreementCheck = 221, IdNext = 222, IdBack = 223;
        private static IntPtr _agreementCheck, _next, _back;
        private static bool _accepted, _agreementReady;
        private static bool AgreementPage => !_uninstall && !_accepted && !_installStarted;

        private static void CreateAgreementControls(Metrics m)
        {
            _agreementCheck = Ctrl(IdAgreementCheck, "BUTTON", "", BsAutoCheckbox | WsTabstop | WsGroup,
                m.ContentX, m.DetailY + m.DetailH + P(8), m.ContentW, m.ChkH, _fontBody, visible: false);
            _next = Ctrl(IdNext, "BUTTON", "", BsOwnerDraw | WsTabstop,
                m.PrimaryX, m.BtnY, m.PrimaryW, m.BtnH, _fontBody, visible: false);
            _back = Ctrl(IdBack, "BUTTON", InstallerText.T("setup.button.back"), BsOwnerDraw | WsTabstop,
                m.LangRowButtonX, m.BtnY, m.SecondaryW, m.BtnH, _fontBody, visible: false);
            _ = Native.EnableWindow(_next, false);
        }

        private static bool AgreementChecked() => _agreementReady
            && Native.SendMessageW(_agreementCheck, BmGetCheck, IntPtr.Zero, IntPtr.Zero) == (IntPtr)BstChecked;

        private static void UpdateNext()
        {
            _ = Native.EnableWindow(_next, AgreementChecked());
            _ = Native.InvalidateRect(_next, IntPtr.Zero, true);
        }

        private static void LoadAgreement()
        {
            _agreementReady = false;
            _ = Native.SendMessageW(_agreementCheck, BmSetCheck, IntPtr.Zero, IntPtr.Zero);
            _ = Native.EnableWindow(_agreementCheck, false);
            _ = Native.SetWindowTextW(_next, InstallerText.T("setup.button.next"));
            _ = Native.SetWindowTextW(_detail, InstallerText.T("setup.agreement.unavailable"));
            UpdateNext();
            using var resource = typeof(Program).Assembly.GetManifestResourceStream("SoftwareLicense.txt");
            if (resource is null ||
                !InstallerText.TryGet("setup.community.consent", out var terms) || string.IsNullOrWhiteSpace(terms) ||
                !InstallerText.TryGet("setup.agreement.check", out var check) || string.IsNullOrWhiteSpace(check)) return;
            using var reader = new StreamReader(resource);
            var license = reader.ReadToEnd().Trim();
            if (license.Length == 0) return;

            string text = (terms.Trim() + "\n\n" + license).ReplaceLineEndings("\r\n");
            _agreementReady = Native.SetWindowTextW(_agreementCheck, check)
                && Native.SetWindowTextW(_detail, text) && Native.GetWindowTextLengthW(_detail) == text.Length;
            _ = Native.SendMessageW(_detail, EmSetSel, IntPtr.Zero, IntPtr.Zero);
            _ = Native.EnableWindow(_agreementCheck, _agreementReady);
            _ = Native.InvalidateRect(_agreementCheck, IntPtr.Zero, true);
        }

        private static void SetAgreementPage(bool show)
        {
            if (_uninstall || _installStarted || _metrics is null || (!show && !AgreementChecked())) return;
            _accepted = !show;
            foreach (var control in new[] { _pathLabel, _rootEdit, _btnBrowse, _hint, _error, _chk, _chkAutoStart,
                _langLabel, _profileLabel, _modelButton, _btnInstall, _back })
                _ = Native.ShowWindow(control, show ? SwHide : SwShow);
            foreach (var control in new[] { _detail, _agreementCheck, _next })
                _ = Native.ShowWindow(control, show ? SwShow : SwHide);

            if (show) LoadAgreement();
            else
            {
                _ = Native.SetWindowTextW(_detail, "");
                _ = Native.SetFocus(_rootEdit);
                _ = Native.SendMessageW(_rootEdit, EmSetSel, IntPtr.Zero, (IntPtr)(-1));
                SafeLog("installer agreement accepted");
            }
            Reposition(_metrics);
            _ = Native.SetWindowTextW(_status, StateStatusText());
            if (show) _ = Native.SetFocus(_agreementCheck);
            _ = Native.RedrawWindow(_hwnd, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0080 | 0x0100);
        }
    }
}
