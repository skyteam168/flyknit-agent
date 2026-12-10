using System.Text.Json;

namespace Flyknit.Core.Browser;

/// <summary>
/// 在网页里执行的脚本。都是自包含的表达式，返回字符串，WebView2 的 ExecuteScriptAsync 直接能跑。
/// 读页面时给每个能操作的元素打上 data-fk-idx 编号，后面的点击、填写都按编号找元素。
/// </summary>
public static class BrowserScripts
{
    public const int MaxElements = 150;
    public const int MaxText = 6000;

    public static readonly string Snapshot = """
        (() => {
          const MAX = __MAX__, MAXTEXT = __MAXTEXT__;
          const sel = 'a[href],button,input:not([type=hidden]),select,textarea,[role=button],[role=link],[role=tab],[role=menuitem],[role=checkbox],[role=radio],[contenteditable=""],[contenteditable=true],summary';
          document.querySelectorAll('[data-fk-idx]').forEach(e => e.removeAttribute('data-fk-idx'));
          const out = [];
          let i = 0;
          for (const el of document.querySelectorAll(sel)) {
            const r = el.getBoundingClientRect();
            const st = getComputedStyle(el);
            if (r.width < 1 || r.height < 1 || st.visibility === 'hidden' || st.display === 'none' || el.disabled) continue;
            i++;
            el.setAttribute('data-fk-idx', String(i));
            const tag = el.tagName.toLowerCase();
            const type = (el.getAttribute('type') || '').toLowerCase();
            let label = el.getAttribute('aria-label') || el.getAttribute('title') || el.getAttribute('placeholder') || '';
            if (!label && el.labels && el.labels.length) label = el.labels[0].innerText || '';
            if (!label && tag !== 'select') label = (el.innerText || (type === 'submit' || type === 'button' ? el.value : '') || '').trim();
            const item = { index: i, tag, type, role: el.getAttribute('role') || '', name: el.getAttribute('name') || '',
              label: label.replace(/\s+/g, ' ').trim().slice(0, 80), inForm: !!el.closest('form') };
            if (tag === 'a') item.href = el.href;
            if (tag === 'input' || tag === 'textarea') item.value = type === 'password' ? (el.value ? '******' : '') : String(el.value || '').slice(0, 80);
            if (type === 'checkbox' || type === 'radio') item.value = el.checked ? '已勾选' : '未勾选';
            if (tag === 'select') { item.options = [...el.options].slice(0, 30).map(o => o.text.trim()); item.value = el.options[el.selectedIndex] ? el.options[el.selectedIndex].text.trim() : ''; }
            out.push(item);
            if (out.length >= MAX) break;
          }
          const text = (document.body ? document.body.innerText : '').replace(/\n{3,}/g, '\n\n').slice(0, MAXTEXT);
          return JSON.stringify({ url: location.href, title: document.title, text, elements: out });
        })()
        """.Replace("__MAX__", MaxElements.ToString()).Replace("__MAXTEXT__", MaxText.ToString());

    private static string Find(int index) => $"document.querySelector('[data-fk-idx=\"{index}\"]')";

    /// <summary>
    /// AI 鼠标（docs/computer-use.md「看得见 AI 在点哪里」）：动手之前在页面上画一个带「AI」字样的光标，
    /// 从上一次的位置滑到要操作的元素上，落下时一圈波纹，旁边一行说明（宿主给好三语文字）。
    /// 只是显示：画在 shadow DOM 里、鼠标点穿，不改页面内容；几秒没动作自己淡掉。
    /// </summary>
    public static string Point(int index, string verb, string text) => $$$"""
        (() => {
          const el = {{{Find(index)}}};
          if (!el) return 'NOTFOUND';
          el.scrollIntoView({ block: 'center' });
          const r = el.getBoundingClientRect();
          const x = Math.round(r.left + Math.min(r.width / 2, 40)), y = Math.round(r.top + r.height / 2);
          let host = document.querySelector('fk-ai-pointer');
          if (!host) {
            host = document.createElement('fk-ai-pointer');
            host.style.cssText = 'position:fixed;inset:0;pointer-events:none;z-index:2147483647;';
            const root = host.attachShadow({ mode: 'open' });
            root.innerHTML = `<style>
              .p{position:fixed;left:0;top:0;transition:transform .32s cubic-bezier(.2,.7,.3,1),opacity .4s;will-change:transform}
              .p svg{filter:drop-shadow(0 2px 3px rgba(0,0,0,.35))}
              .b{position:absolute;left:22px;top:20px;white-space:nowrap;max-width:280px;overflow:hidden;text-overflow:ellipsis;
                 padding:3px 9px;border-radius:999px;background:#4f46e5;color:#fff;font:600 12px/1.4 system-ui,'Microsoft YaHei',sans-serif}
              .r{position:absolute;left:-14px;top:-14px;width:28px;height:28px;border-radius:50%;border:2px solid #6366f1;opacity:0}
              .r.go{animation:fkr .6s ease-out}
              .f{position:fixed;border:2px solid #6366f1;border-radius:6px;box-shadow:0 0 0 4px rgba(99,102,241,.18);opacity:0;transition:opacity .3s}
              @keyframes fkr{from{transform:scale(.4);opacity:.9}to{transform:scale(1.8);opacity:0}}
            </style><div class="f"></div><div class="p"><div class="r"></div>
              <svg width="22" height="26" viewBox="0 0 22 26"><path d="M2 2 L2 21 L7.5 16 L11 24 L14.5 22.5 L11 15 L19 15 Z" fill="#4f46e5" stroke="#fff" stroke-width="2" stroke-linejoin="round"/></svg>
              <div class="b"></div></div>`;
            (document.body || document.documentElement).appendChild(host);
            const p0 = host.shadowRoot.querySelector('.p');
            p0.style.transform = `translate(${Math.round(innerWidth / 2)}px, ${Math.round(innerHeight * 0.8)}px)`;
          }
          const root = host.shadowRoot, p = root.querySelector('.p'), ring = root.querySelector('.r'), b = root.querySelector('.b'), f = root.querySelector('.f');
          b.textContent = {{{JsonSerializer.Serialize(text)}}};
          p.style.opacity = '1';
          void p.offsetWidth;
          p.style.transform = `translate(${x}px, ${y}px)`;
          const verb = {{{JsonSerializer.Serialize(verb)}}};
          Object.assign(f.style, { left: (r.left - 3) + 'px', top: (r.top - 3) + 'px', width: (r.width + 6) + 'px', height: (r.height + 6) + 'px' });
          f.style.opacity = verb === 'type' || verb === 'select' ? '1' : '0';
          clearTimeout(host._t1); clearTimeout(host._t2);
          host._t1 = setTimeout(() => { ring.classList.remove('go'); void ring.offsetWidth; ring.classList.add('go'); }, 320);
          host._t2 = setTimeout(() => { p.style.opacity = '0'; f.style.opacity = '0'; }, 3500);
          return 'OK';
        })()
        """;

    public static string Click(int index) => $$"""
        (() => {
          const el = {{Find(index)}};
          if (!el) return 'NOTFOUND';
          el.scrollIntoView({ block: 'center' });
          el.click();
          return 'OK';
        })()
        """;

    public static string Type(int index, string text, bool submit) => $$"""
        (() => {
          const el = {{Find(index)}};
          if (!el) return 'NOTFOUND';
          const text = {{JsonSerializer.Serialize(text)}};
          el.scrollIntoView({ block: 'center' });
          el.focus();
          if (el.isContentEditable) {
            el.innerText = text;
          } else {
            const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
            const setter = Object.getOwnPropertyDescriptor(proto, 'value').set;
            setter.call(el, text);
          }
          el.dispatchEvent(new Event('input', { bubbles: true }));
          el.dispatchEvent(new Event('change', { bubbles: true }));
          if ({{(submit ? "true" : "false")}}) {
            const opts = { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true };
            el.dispatchEvent(new KeyboardEvent('keydown', opts));
            el.dispatchEvent(new KeyboardEvent('keyup', opts));
            const form = el.form || el.closest('form');
            if (form) { if (form.requestSubmit) form.requestSubmit(); else form.submit(); }
          }
          return 'OK';
        })()
        """;

    /// <summary>
    /// 密码保管箱代填（docs/password-vault.md）：在页面里再核对一次网站（主机名完全相同）和框的类型，再填。
    /// 返回 OK / HOST / KIND / NOTFOUND。脚本里带着密码，调用方不得记录脚本内容。
    /// </summary>
    public static string FillSecret(int index, string secret, bool password, IReadOnlyCollection<string> hosts) => $$"""
        (() => {
          const hosts = {{JsonSerializer.Serialize(hosts.Select(h => h.ToLowerInvariant()))}};
          const here = location.hostname.toLowerCase().replace(/\.$/, '');
          if (!hosts.includes(here)) return 'HOST';
          const el = {{Find(index)}};
          if (!el || !(el instanceof HTMLInputElement)) return el ? 'KIND' : 'NOTFOUND';
          const isPwd = el.type === 'password';
          if ({{(password ? "!isPwd" : "isPwd || ['hidden','checkbox','radio','file','submit','button'].includes(el.type)")}}) return 'KIND';
          el.scrollIntoView({ block: 'center' });
          el.focus();
          Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(el, {{JsonSerializer.Serialize(secret)}});
          el.dispatchEvent(new Event('input', { bubbles: true }));
          el.dispatchEvent(new Event('change', { bubbles: true }));
          return 'OK';
        })()
        """;

    public static string Select(int index, string option) => $$"""
        (() => {
          const el = {{Find(index)}};
          if (!el || el.tagName !== 'SELECT') return 'NOTFOUND';
          const want = {{JsonSerializer.Serialize(option)}}.trim();
          const opt = [...el.options].find(o => o.text.trim() === want || o.value === want)
            || [...el.options].find(o => o.text.trim().includes(want));
          if (!opt) return 'NOOPTION';
          el.value = opt.value;
          el.dispatchEvent(new Event('input', { bubbles: true }));
          el.dispatchEvent(new Event('change', { bubbles: true }));
          return 'OK';
        })()
        """;

    public static string Scroll(bool down) => $"(() => {{ window.scrollBy(0, {(down ? "" : "-")}Math.round(window.innerHeight * 0.8)); return 'OK'; }})()";

    public const string Back = "(() => { history.back(); return 'OK'; })()";

    /// <summary>员工点遮罩上的「接管」时，页面发给宿主的消息。页面自己也能发，但最多只是把遮罩去掉，不涉及权限。</summary>
    public const string TakeControlMessage = "fk:take-control";

    /// <summary>
    /// AI 操作时盖在网页上的遮罩（参照 Cursor 的 Take Control）。每个新页面创建时注入一次，定义 window.__fkGuard(on, text, button)。
    /// - 放在 closed shadow DOM 里：读页面（querySelectorAll、body.innerText）看不到它，不会被当成可点的元素；
    /// - 挡的是员工的真实点击和按键（isTrusted）：AI 用脚本触发的 click / input / keydown 不受影响；
    /// - 滚轮不挡，员工可以上下看 AI 在做什么。
    /// </summary>
    public static readonly string Guard = """
        (() => {
          if (window.__fkGuard) return;
          let host = null, on = false, label = '', button = '';
          const blocked = ['mousedown', 'mouseup', 'click', 'dblclick', 'contextmenu', 'pointerdown', 'pointerup', 'touchstart', 'keydown', 'keypress', 'keyup', 'paste', 'drop'];
          const stop = (e) => {
            if (!on || !e.isTrusted || e.target === host) return;
            e.preventDefault(); e.stopImmediatePropagation();
          };
          blocked.forEach((t) => window.addEventListener(t, stop, true));
          const render = () => {
            if (!document.documentElement) return;
            if (!on) { if (host) host.style.display = 'none'; return; }
            if (!host) {
              host = document.createElement('fk-ai-guard');
              const root = host.attachShadow({ mode: 'closed' });
              root.innerHTML = `
                <style>
                  .veil { position: fixed; inset: 0; z-index: 2147483647; cursor: not-allowed;
                    background: rgba(24, 28, 48, .10); backdrop-filter: saturate(.9);
                    box-shadow: inset 0 0 0 3px rgba(52, 70, 201, .55);
                    display: flex; align-items: flex-end; justify-content: center; padding-bottom: 28px;
                    font: 13px/1.4 "Segoe UI", "Microsoft YaHei", system-ui, sans-serif; }
                  .pill { display: flex; align-items: center; gap: 10px; padding: 8px 8px 8px 14px; cursor: default;
                    border-radius: 999px; background: rgba(22, 24, 34, .92); color: #fff;
                    box-shadow: 0 8px 28px -6px rgba(0, 0, 0, .45); }
                  .mouse { width: 18px; height: 18px; color: #9fb0ff; animation: nudge 1.6s ease-in-out infinite; }
                  @keyframes nudge { 0%, 100% { transform: translate(0, 0); } 50% { transform: translate(3px, 3px); } }
                  button { border: 0; border-radius: 999px; padding: 6px 14px; cursor: pointer;
                    background: #3446c9; color: #fff; font: inherit; font-weight: 600; }
                  button:hover { background: #2a3aad; }
                </style>
                <div class="veil"><div class="pill">
                  <svg class="mouse" viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><path d="M5 3l14 7.5-6.2 1.7L10 18.5z"/></svg>
                  <span class="label"></span><button type="button"></button>
                </div></div>`;
              root.querySelector('button').addEventListener('click', () => {
                try { window.chrome.webview.postMessage('__MSG__'); } catch (_) {}
              });
              host.__fk = root;
            }
            host.__fk.querySelector('.label').textContent = label;
            host.__fk.querySelector('button').textContent = button;
            host.style.display = '';
            if (!host.isConnected) document.documentElement.appendChild(host);
          };
          window.__fkGuard = (next, text, btn) => { on = !!next; label = text || ''; button = btn || ''; render(); return 'OK'; };
          document.addEventListener('DOMContentLoaded', render);
        })();
        """.Replace("__MSG__", TakeControlMessage);

    /// <summary>打开 / 去掉遮罩（文字由宿主按界面语言给）。页面还没注入过时什么都不做。</summary>
    public static string SetGuard(bool on, string text, string button) =>
        $"(() => window.__fkGuard ? window.__fkGuard({(on ? "true" : "false")}, {JsonSerializer.Serialize(text)}, {JsonSerializer.Serialize(button)}) : 'NONE')()";

    /// <summary>录制脚本发给宿主的消息都以这个开头（后面是 JSON），和「接管」按钮的消息区分开。</summary>
    public const string DemoMessagePrefix = "__fk_demo__";

    /// <summary>
    /// 演示录制（docs/demonstrations.md）：员工自己操作网页时，记下点了什么、在哪个框里填了什么、选了什么。
    /// 只听员工真实的操作（isTrusted），只在宿主打开录制后才发；密码框、验证码框、卡号框只报「填了」，不取值。
    /// 每个新页面都会注入，但默认不录；宿主每次页面加载完再调 <see cref="SetRecording"/>。
    /// </summary>
    public static readonly string Recorder = """
        (() => {
          if (window.__fkRec) return;
          let on = false;
          let texts = { lock: '' };
          const PREFIX = '__PREFIX__';
          const clip = (s, n) => (s || '').replace(/\s+/g, ' ').trim().slice(0, n || 120);
          // 录制提示画在一个独立的层里（shadow DOM，页面样式影响不到；pointer-events:none，点不到、不挡页面）
          let layer = null;
          const ui = () => {
            if (layer && layer.isConnected) return layer.shadowRoot;
            layer = document.createElement('fk-rec-layer');
            layer.style.cssText = 'position:fixed;inset:0;pointer-events:none;z-index:2147483647';
            const root = layer.attachShadow({ mode: 'closed' });
            root.innerHTML = '<style>'
              + '.hit{position:fixed;border:2px solid #e5484d;border-radius:6px;box-shadow:0 0 0 4px rgba(229,72,77,.25);animation:fk 1s ease-out forwards}'
              + '@keyframes fk{0%{opacity:1;transform:scale(1.06)}30%{transform:scale(1)}100%{opacity:0}}'
              + '.lock{position:fixed;padding:3px 8px;border-radius:6px;background:#1f2937;color:#fff;font:12px/1.4 system-ui,sans-serif;white-space:nowrap}'
              + '</style>';
            layer.__root = root;
            (document.documentElement || document.body).appendChild(layer);
            return root;
          };
          const rootOf = () => (layer && layer.isConnected ? layer.__root : ui());
          const flash = (el) => {
            if (!on || !(el instanceof Element)) return;
            try {
              const r = el.getBoundingClientRect();
              if (r.width <= 0 || r.height <= 0) return;
              const box = document.createElement('div');
              box.className = 'hit';
              box.style.cssText = `left:${r.left - 3}px;top:${r.top - 3}px;width:${r.width + 6}px;height:${r.height + 6}px`;
              rootOf().appendChild(box);
              setTimeout(() => box.remove(), 1100);
            } catch (_) {}
          };
          let lockTip = null;
          const hideLock = () => { if (lockTip) { lockTip.remove(); lockTip = null; } };
          const showLock = (el) => {
            hideLock();
            if (!on || !texts.lock) return;
            try {
              const r = el.getBoundingClientRect();
              lockTip = document.createElement('div');
              lockTip.className = 'lock';
              lockTip.textContent = texts.lock;
              lockTip.style.left = `${Math.max(4, r.left)}px`;
              lockTip.style.top = `${r.top > 30 ? r.top - 26 : r.bottom + 4}px`;
              rootOf().appendChild(lockTip);
            } catch (_) {}
          };
          const send = (o, el) => {
            if (!on) return;
            try {
              window.chrome.webview.postMessage(PREFIX + JSON.stringify(Object.assign({ source: 'browser', url: location.href, title: document.title }, o)));
            } catch (_) {}
            flash(el);
          };
          const byId = (id) => { const e = id && document.getElementById(id); return e ? clip(e.innerText || e.textContent) : ''; };
          const labelOf = (el) => {
            if (!el) return '';
            const aria = el.getAttribute('aria-label');
            if (aria) return clip(aria);
            const by = el.getAttribute('aria-labelledby');
            if (by) { const t = by.split(/\s+/).map(byId).join(' ').trim(); if (t) return clip(t); }
            if (el.labels && el.labels.length) return clip(el.labels[0].innerText || el.labels[0].textContent);
            const tag = el.tagName;
            if (tag === 'INPUT' && /^(submit|button|reset)$/i.test(el.type)) return clip(el.value);
            if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return clip(el.getAttribute('placeholder') || el.getAttribute('title') || el.name || '');
            const img = el.querySelector && el.querySelector('img[alt]');
            return clip(el.innerText || el.textContent || el.getAttribute('title') || (img && img.alt) || '');
          };
          const roleOf = (el) => {
            const r = el.getAttribute('role');
            if (r) return r;
            const t = el.tagName.toLowerCase();
            if (t === 'a') return 'link';
            if (t === 'select') return 'combobox';
            if (t === 'textarea') return 'textbox';
            if (t === 'input') return /^(checkbox|radio)$/i.test(el.type) ? el.type.toLowerCase() : /^(submit|button|reset)$/i.test(el.type) ? 'button' : 'textbox';
            return t === 'summary' ? 'button' : t;
          };
          const secret = (el) => el.type === 'password' || /password|one-time-code|cc-/i.test(el.getAttribute('autocomplete') || '');
          const hints = (el) => [el.name, el.id, el.getAttribute('autocomplete'), el.getAttribute('inputmode')].filter(Boolean).join(' ');
          const clickable = 'a,button,summary,[role=button],[role=link],[role=menuitem],[role=tab],[role=option],[role=checkbox],[role=radio],[role=switch],input[type=submit],input[type=button],input[type=reset],input[type=checkbox],input[type=radio],input[type=image]';
          window.addEventListener('click', (e) => {
            if (!on || !e.isTrusted) return;
            const el = e.target instanceof Element ? e.target.closest(clickable) : null;
            if (!el) return;
            send({ kind: 'click', label: labelOf(el), role: roleOf(el) }, el);
          }, true);
          window.addEventListener('change', (e) => {
            if (!on || !e.isTrusted) return;
            const el = e.target;
            if (!(el instanceof Element)) return;
            if (el.tagName === 'SELECT') {
              const opt = el.selectedOptions && el.selectedOptions[0];
              send({ kind: 'select', label: labelOf(el), role: 'combobox', value: clip(opt ? opt.text : el.value, 200), hints: hints(el) }, el);
              return;
            }
            if ((el.tagName === 'INPUT' && !/^(checkbox|radio|submit|button|reset|image|file|hidden)$/i.test(el.type)) || el.tagName === 'TEXTAREA') {
              const pw = secret(el);
              send({ kind: 'input', label: labelOf(el), role: 'textbox', inputType: el.type || 'text', hints: hints(el), password: pw, value: pw ? null : clip(el.value, 200) }, el);
            }
          }, true);
          window.addEventListener('submit', (e) => {
            if (!on) return;
            const form = e.target;
            const btn = e.submitter || (form.querySelector && form.querySelector('button[type=submit],input[type=submit]'));
            send({ kind: 'submit', label: btn ? labelOf(btn) : clip(form.getAttribute && form.getAttribute('aria-label')) });
          }, true);
          window.addEventListener('keydown', (e) => {
            if (!on || !e.isTrusted || e.key !== 'Enter' || e.isComposing) return;
            const el = e.target;
            if (el instanceof Element && el.tagName === 'INPUT' && !secret(el)) {
              // 回车之前先把框里的内容报上去（很多页面回车就查询，change 不一定先触发）
              send({ kind: 'input', label: labelOf(el), role: 'textbox', inputType: el.type || 'text', hints: hints(el), value: clip(el.value, 200) }, el);
              send({ kind: 'key', label: 'Enter' });
            }
          }, true);
          // 进到密码框、验证码框：在旁边提示「这一栏不录」，员工放心输
          window.addEventListener('focusin', (e) => {
            const el = e.target;
            if (on && el instanceof Element && el.tagName === 'INPUT' && secret(el)) showLock(el);
            else hideLock();
          }, true);
          window.addEventListener('focusout', hideLock, true);
          window.addEventListener('scroll', hideLock, true);
          window.__fkRec = (next, t) => {
            const was = on;
            on = !!next;
            if (t && typeof t === 'object') texts = Object.assign(texts, t);
            if (on && !was) send({ kind: 'open' });
            if (!on) { hideLock(); if (layer) { layer.remove(); layer = null; } }
            return 'OK';
          };
        })();
        """.Replace("__PREFIX__", DemoMessagePrefix);

    /// <summary>
    /// 打开 / 关掉这个页面的录制（暂停时也是关掉）。<paramref name="lockText"/> 是员工进到密码框时旁边显示的提示（「这一栏不录」）。
    /// 页面还没注入过时什么都不做。
    /// </summary>
    public static string SetRecording(bool on, string lockText = "") =>
        $"(() => window.__fkRec ? window.__fkRec({(on ? "true" : "false")}, {{ lock: {JsonSerializer.Serialize(lockText)} }}) : 'NONE')()";

    /// <summary>读页面脚本返回的 JSON。</summary>
    public static BrowserPage ParsePage(string json) =>
        JsonSerializer.Deserialize<BrowserPage>(json) ?? new BrowserPage();
}
