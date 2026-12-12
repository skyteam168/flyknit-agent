using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Mac.Native;
using Flyknit.Client.Services;
using Flyknit.Core.Agent;
using Flyknit.Core.Gateway;
using Flyknit.Core.Translation;

namespace Flyknit.Client.Mac;

/// <summary>
/// 划词翻译的小浮窗（对应 Windows 的 TranslatePopup，同一套文案和行为）：出现在鼠标旁边，上面是原文（可以改），
/// 下面是边出边显示的译文。点别处就关（钉住后不关），Esc 关，回车用改过的原文重新翻译（⇧回车换行），
/// 「在主窗口继续」把这段文字带到翻译模式里。
/// 不激活程序的浮动面板：浮窗拿键盘焦点，员工原来的程序还在前台，关掉后焦点回到那里。
/// 翻译走服务端网关（translate 场景），和 Windows 一样。全部在主线程上调。
/// </summary>
internal sealed class MacTranslatePopup
{
    private const double Width = 400;
    private const double Inset = 14;

    private enum Act
    {
        Target,
        Pin,
        Close,
        Copy,
        Continue,
        Settings,
    }

    private static MacTranslatePopup? _current;
    private static IntPtr _targetClass;

    private readonly IChatGateway _gateway;
    private readonly AppSettings _settings;
    private readonly string _uiLanguage;
    private readonly Action<Action> _post;
    private readonly IntPtr _panel;
    private readonly IntPtr _content;
    private readonly IntPtr _body;
    private readonly IntPtr _target;
    private readonly IntPtr _source;
    private readonly IntPtr _result;
    private readonly IntPtr _status;
    private readonly IntPtr _languages;
    private readonly IntPtr _pin;
    private readonly IntPtr _copy;
    private readonly IntPtr _continue;
    private readonly IntPtr _settingsButton;
    private readonly List<string> _codes;
    private readonly ObjC.NSPoint _anchor;
    private CancellationTokenSource? _cts;
    private bool _closed;

    /// <summary>员工点了「在主窗口继续」：原文、目标语言。</summary>
    public event Action<string, string>? ContinueRequested;

    public event Action? Closed;

    /// <summary>选区太长被截过：告诉员工只翻了前面一段。</summary>
    public bool Truncated { get; init; }

    /// <summary>没有「辅助功能」权限，没读到选区：提示员工去允许，并给一个打开系统设置的按钮。</summary>
    public bool NeedsPermission { get; init; }

    /// <summary>正在输密码（安全输入开着），没有读选区。</summary>
    public bool SecureInput { get; init; }

    private MacTranslatePopup(IChatGateway gateway, AppSettings settings, string uiLanguage, Action<Action> post, string text, ObjC.NSPoint anchor)
    {
        _gateway = gateway;
        _settings = settings;
        _uiLanguage = uiLanguage;
        _post = post;
        _anchor = anchor;
        _codes = Languages.TranslateTargets.Keys.ToList();
        _target = ObjC.Send(ObjC.Send(TargetClass(), ObjC.Sel("alloc")), ObjC.Sel("init"));
        var action = ObjC.Sel("flyknitTranslate:");

        (_panel, _content, _body) = MacUi.CreatePanel(NativeStrings.T("sel.title"), Width, 260, settings.Theme, () => _current?.Close(), Inset, 8);
        ObjC.SendBool(_panel, ObjC.Sel("setMovableByWindowBackground:"), true); // 按住空白处能拖走

        // ---- 顶部：标题、目标语言、钉住、关闭 ----
        var header = MacUi.Stack(vertical: false, spacing: 6);
        MacUi.Width(header, Width - Inset * 2);
        MacUi.AddLeft(header, MacUi.Label(NativeStrings.T("sel.title"), 13, bold: true));
        _languages = ObjC.New("NSPopUpButton");
        foreach (var code in _codes)
        {
            ObjC.Send(_languages, ObjC.Sel("addItemWithTitle:"), ObjC.Str(NativeStrings.T("lang." + code)));
        }
        ObjC.Send(_languages, ObjC.Sel("setTarget:"), _target);
        ObjC.Send(_languages, ObjC.Sel("setAction:"), action);
        ObjC.SendNInt(_languages, ObjC.Sel("setTag:"), (nint)Act.Target);
        ObjC.SendNInt(_languages, ObjC.Sel("setControlSize:"), 1);
        ObjC.Send(_languages, ObjC.Sel("setFont:"), MacUi.Font(12));
        ObjC.Send(_languages, ObjC.Sel("setToolTip:"), ObjC.Str(NativeStrings.T("sel.target")));
        MacUi.AddRight(header, _languages);
        ObjC.Send(_languages, ObjC.Sel("release"));
        _pin = MacUi.Button(_target, "📌", action, (nint)Act.Pin);
        ObjC.SendNInt(_pin, ObjC.Sel("setButtonType:"), 1); // 按一下按下、再按一下弹起
        ObjC.Send(_pin, ObjC.Sel("setToolTip:"), ObjC.Str(NativeStrings.T("sel.pin")));
        MacUi.AddRight(header, _pin);
        var close = MacUi.Button(_target, "✕", action, (nint)Act.Close);
        ObjC.SendBool(close, ObjC.Sel("setBordered:"), false);
        ObjC.Send(close, ObjC.Sel("setToolTip:"), ObjC.Str(NativeStrings.T("sel.close")));
        MacUi.AddRight(header, close);

        // ---- 原文（可以改，回车重新翻译）----
        (var sourceScroll, _source) = TextArea(editable: true, height: 64);
        ObjC.Send(_source, ObjC.Sel("setString:"), ObjC.Str(text));
        ObjC.Send(_source, ObjC.Sel("setTextColor:"), ObjC.Send(ObjC.Class("NSColor"), ObjC.Sel("secondaryLabelColor")));
        ObjC.Send(_source, ObjC.Sel("setDelegate:"), _target);
        ObjC.Send(sourceScroll, ObjC.Sel("setToolTip:"), ObjC.Str(NativeStrings.T("sel.sourceHint")));
        var line = ObjC.New("NSBox");
        ObjC.SendNInt(line, ObjC.Sel("setBoxType:"), 2); // 分隔线
        MacUi.Width(line, Width - Inset * 2);

        // ---- 译文 ----
        (var resultScroll, _result) = TextArea(editable: false, height: 150);
        ObjC.Send(_result, ObjC.Sel("setFont:"), MacUi.Font(14));

        // ---- 底部：状态、打开系统设置、复制、在主窗口继续 ----
        _status = MacUi.Label("", 11.5, secondary: true, wrap: true);
        MacUi.Width(_status, Width - Inset * 2);
        var footer = MacUi.Stack(vertical: false, spacing: 6);
        MacUi.Width(footer, Width - Inset * 2);
        _settingsButton = MacUi.Button(_target, NativeStrings.T("sel.openSettings"), action, (nint)Act.Settings);
        _copy = MacUi.Button(_target, NativeStrings.T("sel.copy"), action, (nint)Act.Copy);
        _continue = MacUi.Button(_target, NativeStrings.T("sel.continue"), action, (nint)Act.Continue);
        ObjC.Send(_continue, ObjC.Sel("setKeyEquivalent:"), ObjC.Str("")); // 回车留给原文框
        MacUi.AddLeft(footer, _settingsButton);
        MacUi.AddRight(footer, _copy);
        MacUi.AddRight(footer, _continue);

        foreach (var view in new[] { header, sourceScroll, line, resultScroll, _status, footer })
        {
            MacUi.Add(_body, view);
        }
        ObjC.Send(line, ObjC.Sel("release"));
    }

    /// <summary>弹出浮窗（关掉上一个）。anchor：按热键那一刻鼠标的位置（全局坐标）。</summary>
    internal static MacTranslatePopup? Open(IChatGateway gateway, AppSettings settings, string uiLanguage, Action<Action> post,
        string text, ObjC.NSPoint anchor, bool truncated, bool needsPermission, bool secureInput)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }
        _current?.Close();
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            var popup = new MacTranslatePopup(gateway, settings, uiLanguage, post, text, anchor)
            {
                Truncated = truncated,
                NeedsPermission = needsPermission,
                SecureInput = secureInput,
            };
            _current = popup;
            popup.Show();
            return popup;
        }
        catch (Exception ex)
        {
            Log.Warn("划词翻译浮窗创建失败", ex);
            return null;
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }

    public bool IsVisible => !_closed && ObjC.SendReturnBool(_panel, ObjC.Sel("isVisible"));

    /// <summary>自检用：现在状态栏的文字、译文。</summary>
    internal string StatusText => ObjC.ToManaged(ObjC.Send(_status, ObjC.Sel("stringValue"))) ?? "";

    internal string SourceText => ObjC.ToManaged(ObjC.Send(_source, ObjC.Sel("string"))) ?? "";

    private void Show()
    {
        ObjC.SendBool(_settingsButton, ObjC.Sel("setHidden:"), !NeedsPermission);
        var empty = SourceText.Trim().Length == 0;
        ObjC.SendBool(_continue, ObjC.Sel("setEnabled:"), !empty);
        ObjC.SendBool(_copy, ObjC.Sel("setEnabled:"), false);
        if (empty)
        {
            SetStatus(NeedsPermission ? NativeStrings.T("sel.permission")
                : SecureInput ? NativeStrings.T("sel.secureInput")
                : NativeStrings.T("sel.empty"));
            ShowTarget(SelectionTranslation.PickTarget("", _settings.SelectionTranslateTo, _uiLanguage).Target);
        }
        Place();
        // 不激活程序也能拿键盘焦点（不激活程序的面板）：员工原来的程序还在前台
        ObjC.Send(_panel, ObjC.Sel("makeKeyAndOrderFront:"), IntPtr.Zero);
        ObjC.Send(_panel, ObjC.Sel("makeFirstResponder:"), _source);
        // 点到别处（面板不再是键盘焦点）就收起；钉住了就留着
        var center = ObjC.Send(ObjC.Class("NSNotificationCenter"), ObjC.Sel("defaultCenter"));
        ObjC.Send(center, ObjC.Sel("addObserver:selector:name:object:"),
            _target, ObjC.Sel("flyknitResigned:"), ObjC.Str("NSWindowDidResignKeyNotification"), _panel);
        if (!empty)
        {
            _ = TranslateAsync(null);
        }
    }

    /// <summary>放在鼠标右下方；下面放不下就放到上面；超出屏幕就往里挪。</summary>
    private void Place()
    {
        var height = MacUi.FitHeight(_content, _body, Inset);
        var area = MacFloatingBall.VisibleAreaAt(_anchor.X, _anchor.Y);
        var below = _anchor.Y - 16 - height;
        var y = below >= area.Y + 4 ? below : _anchor.Y + 16;
        MacUi.Place(_panel, area, _anchor.X + 12, y, Width, height);
    }

    public void Close()
    {
        if (_closed)
        {
            return;
        }
        _closed = true;
        _cts?.Cancel();
        var center = ObjC.Send(ObjC.Class("NSNotificationCenter"), ObjC.Sel("defaultCenter"));
        ObjC.Send(center, ObjC.Sel("removeObserver:"), _target);
        ObjC.Send(_panel, ObjC.Sel("orderOut:"), IntPtr.Zero);
        MacUi.Forget(_panel);
        ObjC.Send(_panel, ObjC.Sel("release"));
        if (_current == this)
        {
            _current = null;
        }
        Closed?.Invoke();
    }

    // ---------- 翻译 ----------

    /// <param name="chosen">员工在下拉框里明确选的目标语言；null 表示按设置自动挑。</param>
    private async Task TranslateAsync(string? chosen)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        var ct = cts.Token;

        var source = SourceText;
        var (text, truncated) = SelectionTranslation.Clean(source);
        truncated |= Truncated && source.Length >= SelectionTranslation.MaxChars;
        if (text.Length == 0)
        {
            SetResult("");
            SetStatus(NativeStrings.T("sel.empty"));
            ObjC.SendBool(_copy, ObjC.Sel("setEnabled:"), false);
            return;
        }

        string target, fallback;
        if (chosen is not null)
        {
            // 下拉框里选了什么就译成什么，不再替员工「换一个」
            target = chosen;
            fallback = SelectionTranslation.Alternative(chosen, _uiLanguage);
        }
        else
        {
            (target, fallback) = SelectionTranslation.PickTarget(text, _settings.SelectionTranslateTo, _uiLanguage);
        }
        ShowTarget(target);
        SetResult("");
        SetStatus(NativeStrings.T("sel.working"));
        ObjC.SendBool(_copy, ObjC.Sel("setEnabled:"), false);

        var sink = new Sink(this, ct);
        try
        {
            var request = SelectionTranslation.BuildRequest(text, target, fallback, SelectionTranslation.NewConversationId());
            var turn = await Task.Run(() => _gateway.CompleteAsync(request, sink, ct), ct);
            var translated = SelectionTranslation.StripThinking(turn.Content).Trim();
            _post(() =>
            {
                if (ct.IsCancellationRequested || _closed)
                {
                    return;
                }
                SetResult(translated);
                ObjC.SendBool(_copy, ObjC.Sel("setEnabled:"), translated.Length > 0);
                SetStatus(translated.Length == 0 ? NativeStrings.T("sel.noResult")
                    : truncated ? string.Format(NativeStrings.T("sel.truncated"), SelectionTranslation.MaxChars)
                    : "");
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 改了语言或关掉了浮窗
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }
            Log.Warn($"划词翻译失败：{ex.Message}");
            var message = ex switch
            {
                GatewayException { StatusCode: 401 or 403 } => NativeStrings.T("sel.error.auth"),
                GatewayException { StatusCode: 429 } => NativeStrings.T("sel.error.busy"),
                GatewayException { IsNetworkError: true } or HttpRequestException or TaskCanceledException => NativeStrings.T("sel.error.network"),
                _ => string.Format(NativeStrings.T("sel.error.failed"), ex.Message),
            };
            _post(() =>
            {
                if (!_closed)
                {
                    SetStatus(message);
                }
            });
        }
    }

    private void SetStatus(string text)
    {
        ObjC.Send(_status, ObjC.Sel("setStringValue:"), ObjC.Str(text));
        ObjC.SendBool(_status, ObjC.Sel("setHidden:"), text.Length == 0);
        if (!_closed && ObjC.SendReturnBool(_panel, ObjC.Sel("isVisible")))
        {
            Place();
        }
    }

    private void SetResult(string text) => ObjC.Send(_result, ObjC.Sel("setString:"), ObjC.Str(text));

    private void ShowTarget(string code)
    {
        var index = _codes.IndexOf(code);
        if (index >= 0)
        {
            ObjC.SendNInt(_languages, ObjC.Sel("selectItemAtIndex:"), index);
        }
    }

    private string? SelectedTarget()
    {
        var index = ObjC.SendReturnNInt(_languages, ObjC.Sel("indexOfSelectedItem"));
        return index >= 0 && index < _codes.Count ? _codes[(int)index] : null;
    }

    private void OnAction(Act act)
    {
        switch (act)
        {
            case Act.Target:
                if (SelectedTarget() is { } code)
                {
                    // 员工自己选的语言记下来，下次划词默认就译成它
                    _settings.SelectionTranslateTo = code;
                    try
                    {
                        _settings.Save();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"保存划词翻译语言失败：{ex.Message}");
                    }
                    _ = TranslateAsync(code);
                }
                break;
            case Act.Pin:
                break; // 按钮自己记着按下没有；收起时看它
            case Act.Close:
                Close();
                break;
            case Act.Copy:
                var board = ObjC.Send(ObjC.Class("NSPasteboard"), ObjC.Sel("generalPasteboard"));
                ObjC.Send(board, ObjC.Sel("clearContents"));
                ObjC.Send(board, ObjC.Sel("setString:forType:"), ObjC.Send(_result, ObjC.Sel("string")), ObjC.Str("public.utf8-plain-text"));
                SetStatus(NativeStrings.T("sel.copied"));
                break;
            case Act.Continue:
                var (text, _) = SelectionTranslation.Clean(SourceText);
                if (text.Length == 0)
                {
                    return;
                }
                var target = SelectedTarget() ?? SelectionTranslation.PickTarget(text, _settings.SelectionTranslateTo, _uiLanguage).Target;
                Close();
                ContinueRequested?.Invoke(text, target);
                break;
            case Act.Settings:
                MacSelection.OpenPermissionSettings();
                break;
        }
    }

    private bool Pinned => ObjC.SendReturnNInt(_pin, ObjC.Sel("state")) == 1;

    /// <summary>原文框里的按键：回车重新翻译（⇧回车换行），Esc 关掉。返回 true 表示处理过了。</summary>
    private bool OnTextCommand(IntPtr selector)
    {
        if (selector == ObjC.Sel("insertNewline:"))
        {
            var flags = ObjC.SendReturnNInt(ObjC.Send(ObjC.App, ObjC.Sel("currentEvent")), ObjC.Sel("modifierFlags"));
            if ((flags & 0x20000) != 0) // ⇧：换行
            {
                return false;
            }
            _ = TranslateAsync(null);
            return true;
        }
        if (selector == ObjC.Sel("cancelOperation:"))
        {
            Close();
            return true;
        }
        return false;
    }

    /// <summary>边收边显示。回调可能在任意线程上来，统一切回主线程。</summary>
    private sealed class Sink : IStreamSink
    {
        private readonly MacTranslatePopup _popup;
        private readonly CancellationToken _ct;
        private readonly StringBuilder _content = new();
        private readonly object _gate = new();

        public Sink(MacTranslatePopup popup, CancellationToken ct)
        {
            _popup = popup;
            _ct = ct;
        }

        public void OnContent(string delta)
        {
            string snapshot;
            lock (_gate)
            {
                _content.Append(delta);
                snapshot = _content.ToString();
            }
            _popup._post(() =>
            {
                if (!_ct.IsCancellationRequested && !_popup._closed)
                {
                    _popup.SetResult(SelectionTranslation.StripThinking(snapshot).TrimStart());
                }
            });
        }

        public void OnReasoning(string delta)
        {
            // 思考过程不显示
        }
    }

    // ---------- 控件 ----------

    /// <summary>带滚动条的多行文字框（宽度固定、高度固定）。</summary>
    private static (IntPtr Scroll, IntPtr Text) TextArea(bool editable, double height)
    {
        var scroll = ObjC.Send(ObjC.Class("NSTextView"), ObjC.Sel("scrollableTextView"));
        var text = ObjC.Send(scroll, ObjC.Sel("documentView"));
        ObjC.SendBool(scroll, ObjC.Sel("setDrawsBackground:"), false);
        ObjC.SendNInt(scroll, ObjC.Sel("setBorderType:"), 0);
        ObjC.SendBool(text, ObjC.Sel("setDrawsBackground:"), false);
        ObjC.SendBool(text, ObjC.Sel("setRichText:"), false);
        ObjC.SendBool(text, ObjC.Sel("setEditable:"), editable);
        ObjC.SendBool(text, ObjC.Sel("setSelectable:"), true);
        ObjC.SendBool(text, ObjC.Sel("setAllowsUndo:"), editable);
        ObjC.Send(text, ObjC.Sel("setFont:"), MacUi.Font(13));
        ObjC.SendBool(text, ObjC.Sel("setAutomaticQuoteSubstitutionEnabled:"), false);
        ObjC.SendBool(text, ObjC.Sel("setAutomaticDashSubstitutionEnabled:"), false);
        ObjC.SendBool(text, ObjC.Sel("setAutomaticTextReplacementEnabled:"), false);
        MacUi.Width(scroll, Width - Inset * 2);
        MacUi.Height(scroll, height);
        return (scroll, text);
    }

    // ---------- 运行时注册的类 ----------

    private static unsafe IntPtr TargetClass()
    {
        if (_targetClass != IntPtr.Zero)
        {
            return _targetClass;
        }
        var cls = ObjC.objc_allocateClassPair(ObjC.Class("NSObject"), "FlyknitTranslateTarget", IntPtr.Zero);
        ObjC.class_addMethod(cls, ObjC.Sel("flyknitTranslate:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnControl, "v@:@");
        ObjC.class_addMethod(cls, ObjC.Sel("flyknitResigned:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&OnResigned, "v@:@");
        // NSTextView 的 delegate：textView:doCommandBySelector:
        ObjC.class_addMethod(cls, ObjC.Sel("textView:doCommandBySelector:"),
            (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, byte>)&OnTextCommand, "c@:@:");
        ObjC.objc_registerClassPair(cls);
        _targetClass = cls;
        return cls;
    }

    private static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Warn("划词翻译浮窗回调出错", ex);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnControl(IntPtr self, IntPtr cmd, IntPtr sender) =>
        Guard(() => _current?.OnAction((Act)ObjC.SendReturnNInt(sender, ObjC.Sel("tag"))));

    [UnmanagedCallersOnly]
    private static void OnResigned(IntPtr self, IntPtr cmd, IntPtr notification) => Guard(() =>
    {
        if (_current is { _closed: false } popup && !popup.Pinned)
        {
            popup.Close();
        }
    });

    [UnmanagedCallersOnly]
    private static byte OnTextCommand(IntPtr self, IntPtr cmd, IntPtr textView, IntPtr selector)
    {
        var handled = false;
        Guard(() => handled = _current?.OnTextCommand(selector) == true);
        return handled ? (byte)1 : (byte)0;
    }
}
