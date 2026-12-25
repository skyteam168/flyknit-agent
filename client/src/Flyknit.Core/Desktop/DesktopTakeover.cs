namespace Flyknit.Core.Desktop;

/// <summary>
/// 员工一动鼠标就停（docs/computer-use.md 3.8，Skydive 对标第 3 期）：AI 在操作别的程序时，员工自己动了鼠标，
/// 说明员工要用电脑了（或者看到 AI 做错了），立刻停下这个任务、把电脑交还给员工，不和员工抢鼠标。
/// <para>
/// 包在电脑操作驱动外面（所有调用原样转给里面的驱动），顺带记下 AI 自己什么时候在发键鼠输入：
/// - 「上膛」：这个任务里 AI 真的点过、打过字、按过键、滚过（指给员工看、读窗口、截图都不算）；
///   AI 转去「指给员工看」时退膛，员工照着做时动鼠标不会把任务停掉，AI 下次再动手才重新上膛；
/// - AI 正在发输入、以及发完以后 <see cref="GraceMs"/> 里，鼠标动了不算（AI 自己移的光标、系统补发的移动）；
/// - 程序发的移动 / 点击（带「模拟」标记的）不算，在 FlyknitBuddy 自己的窗口上动不算（员工去点提示条上的「停止」也一样会停）；
/// - 员工的移动在 <see cref="WindowMs"/> 里累计超过 <see cref="MoveThreshold"/> 像素才算（碰一下桌子、鼠标轻微漂移不算）；
///   员工按下鼠标键（不在 FlyknitBuddy 窗口上）立刻算。
/// </para>
/// 钩子（Windows 低级鼠标钩子、Mac 事件监听）在宿主里，只负责把每个鼠标事件交给 <see cref="OnMouseMove"/> / <see cref="OnMouseDown"/>。
/// </summary>
public sealed class DesktopTakeover : IDesktopDriver
{
    /// <summary>员工在 <see cref="WindowMs"/> 毫秒里移动超过这么多像素（物理像素 / Mac 的点）才算要接管。</summary>
    public const double MoveThreshold = 80;

    public const long WindowMs = 600;

    /// <summary>AI 发完输入以后这么久里的移动不算。</summary>
    public const long GraceMs = 400;

    private readonly IDesktopDriver _inner;
    private readonly Func<long> _clock;
    private readonly object _gate = new();
    private readonly Queue<(long At, double Distance)> _moves = new();
    private int _acting;
    private bool _armed;
    private long _quietAfter;

    /// <param name="clock">毫秒时钟（测试里换成假的）；默认 <see cref="Environment.TickCount64"/>。</param>
    public DesktopTakeover(IDesktopDriver inner, Func<long>? clock = null)
    {
        _inner = inner;
        _clock = clock ?? (() => Environment.TickCount64);
    }

    /// <summary>里面真正的驱动。</summary>
    public IDesktopDriver Inner => _inner;

    /// <summary>现在员工动鼠标会不会停：上了膛、AI 没在发输入、过了缓冲时间。</summary>
    public bool Armed
    {
        get
        {
            lock (_gate)
            {
                return _armed && _acting == 0 && _clock() >= _quietAfter;
            }
        }
    }

    /// <summary>AI 这一阵在真的动手（上了膛，包括正在发输入）：提示条请员工先别动。只是在读、在指给员工看时为 false。</summary>
    public bool HandsOn
    {
        get
        {
            lock (_gate)
            {
                return _armed;
            }
        }
    }

    /// <summary>
    /// 一次鼠标移动。dx / dy：这次移动的距离；injected：程序发的（带模拟标记）；overSelf：光标在 FlyknitBuddy 自己的窗口上。
    /// 返回 true = 员工要接管了，宿主停下任务。
    /// </summary>
    public bool OnMouseMove(double dx, double dy, bool injected, bool overSelf)
    {
        if (injected || overSelf || !Armed)
        {
            return false;
        }
        var now = _clock();
        lock (_gate)
        {
            _moves.Enqueue((now, Math.Sqrt(dx * dx + dy * dy)));
            while (_moves.Count > 0 && now - _moves.Peek().At > WindowMs)
            {
                _moves.Dequeue();
            }
            if (_moves.Sum(m => m.Distance) < MoveThreshold)
            {
                return false;
            }
            _moves.Clear();
            return true;
        }
    }

    /// <summary>员工按下了鼠标键（左右中键）。返回 true = 要接管。</summary>
    public bool OnMouseDown(bool injected, bool overSelf) => !injected && !overSelf && Armed;

    /// <summary>员工接管、任务停了以后调用：退膛，直到 AI 下次动手。</summary>
    public void Disarm()
    {
        lock (_gate)
        {
            _armed = false;
            _moves.Clear();
        }
    }

    private async Task<DesktopActionResult> Input(Func<Task<DesktopActionResult>> action)
    {
        lock (_gate)
        {
            _acting++;
            _armed = true;
            _moves.Clear();
        }
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _acting--;
                _quietAfter = _clock() + GraceMs;
            }
        }
    }

    // ---------- 原样转给里面的驱动 ----------

    public DesktopSnapshot? Last => _inner.Last;

    public Task<IReadOnlyList<DesktopWindow>> WindowsAsync(CancellationToken ct) => _inner.WindowsAsync(ct);

    public Task<DesktopActionResult> ReadAsync(long handle, CancellationToken ct) => _inner.ReadAsync(handle, ct);

    public Task<DesktopCaptureResult> CaptureAsync(CancellationToken ct) => _inner.CaptureAsync(ct);

    public Task<DesktopActionResult> ClickAsync(int index, CancellationToken ct) => Input(() => _inner.ClickAsync(index, ct));

    public Task<DesktopActionResult> TypeAsync(int index, string text, bool submit, CancellationToken ct) => Input(() => _inner.TypeAsync(index, text, submit, ct));

    public Task<DesktopActionResult> KeyAsync(DesktopKeys.Combo keys, CancellationToken ct) => Input(() => _inner.KeyAsync(keys, ct));

    public Task<DesktopActionResult> ScrollAsync(int index, string direction, int amount, CancellationToken ct) => Input(() => _inner.ScrollAsync(index, direction, amount, ct));

    public Task<DesktopActionResult> ClickAtAsync(double x, double y, string label, CancellationToken ct) => Input(() => _inner.ClickAtAsync(x, y, label, ct));

    public Task<DesktopActionResult> FillSecretAsync(int index, string secret, bool password, IReadOnlyCollection<string> apps, CancellationToken ct) =>
        Input(() => _inner.FillSecretAsync(index, secret, password, apps, ct));

    // 指给员工看：接下来是员工动手，退膛
    public Task<DesktopActionResult> PointAsync(int index, string text, CancellationToken ct)
    {
        Disarm();
        return _inner.PointAsync(index, text, ct);
    }

    public Task<DesktopActionResult> PointAtAsync(double x, double y, string text, CancellationToken ct)
    {
        Disarm();
        return _inner.PointAtAsync(x, y, text, ct);
    }
}
