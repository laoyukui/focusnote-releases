using System.Text;

namespace FocusNote.Services;

/// <summary>
/// 把模型返回的「Markdown + LaTeX」拼成一个可交给 WebView2 渲染的网页（0.9.21 第三步）。
///
/// <para>
/// 为什么不用现成的 Markdown 库：我们只需要一小撮语法（段落、标题、列表、加粗、公式），
/// 引一个 40KB 的库还得再管一次版本升级；而**公式拆分必须自己控制** ——
/// 先把数学段抠出来交给 KaTeX，剩下的文字再走 Markdown，顺序反了就会把
/// <c>_</c>、<c>*</c>、<c>\</c> 这些 LaTeX 记号当成 Markdown 吃掉。
/// </para>
///
/// <para>
/// 答案正文用 **base64** 塞进页面，而不是拼成 JS 字符串：
/// 答案里出现引号、反斜杠、<c>&lt;/script&gt;</c> 的概率不低，
/// 任何一处漏转义就是白屏，而 base64 一个字符都不用小心。
/// 代价是体积涨三成，几 KB 的答案完全无所谓。
/// </para>
///
/// <para>
/// 模板用 <c>"""</c> 原始字符串 + 占位替换，而不是 <c>$$"""</c> 插值：
/// 网页里有 CSS 的 <c>{ }</c> 和 JS 的 <c>}</c> 连写，插值语法会把它们当成界符，
/// 一改样式就编译报错，不如全部交给自己替换。
/// </para>
/// </summary>
internal static class AiAnswerHtml
{
    /// <param name="markdown">模型原样返回的文本。</param>
    /// <param name="dark">深色主题：网页不会继承应用的 RequestedTheme，必须自己指定。</param>
    public static string Build(
        string markdown, bool dark,
        string bg, string fg, string muted, string accent, string divider)
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(markdown));

        return Template
            .Replace("__BG__", bg)
            .Replace("__FG__", fg)
            .Replace("__MUTED__", muted)
            .Replace("__ACCENT__", accent)
            .Replace("__DIVIDER__", divider)
            .Replace("__PAYLOAD__", b64);
    }

    private const string Template = """
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8">
        <link rel="stylesheet" href="katex.min.css">
        <style>
          html, body { margin: 0; padding: 0; background: __BG__; }
          body {
            font-family: "Microsoft YaHei UI", "Segoe UI", "PingFang SC", sans-serif;
            font-size: 15px; line-height: 1.78; color: __FG__;
            padding: 6px 14px 10px 2px;
            -webkit-font-smoothing: antialiased;
            word-break: break-word;
          }
          p { margin: 0 0 11px; }
          p:last-child { margin-bottom: 0; }
          h3 { font-size: 15.5px; margin: 14px 0 8px; font-weight: 600; }
          h3:first-child { margin-top: 2px; }
          b, strong { font-weight: 600; }
          ul, ol { margin: 0 0 11px; padding-left: 22px; }
          li { margin: 3px 0; }
          hr { border: 0; border-top: 1px solid __DIVIDER__; margin: 14px 0; }
          code {
            font-family: "Cascadia Mono", Consolas, monospace;
            background: __DIVIDER__; border-radius: 4px; padding: 1px 4px; font-size: 13px;
          }
          .katex { font-size: 1.06em; }
          .katex-display { margin: 9px 0; overflow-x: auto; overflow-y: hidden; padding: 1px 0; }
          /* KaTeX 的错误态是刺目的红字，压暗一点，别喧宾夺主 */
          .katex-error { color: __MUTED__ !important; }
        </style>
        </head>
        <body>
        <div id="out"></div>
        <script type="text/plain" id="src">__PAYLOAD__</script>
        <script src="katex.min.js"></script>
        <script>
        (function () {
          var raw = new TextDecoder().decode(
            Uint8Array.from(atob(document.getElementById('src').textContent.trim()),
                            function (c) { return c.charCodeAt(0); }));

          function esc(s) {
            return s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
          }

          function math(tex, display) {
            try {
              return katex.renderToString(tex,
                { displayMode: display, throwOnError: false, strict: false });
            } catch (e) {
              return '<code>' + esc(tex) + '</code>';
            }
          }

          // 行内：先抠 $...$ / \(...\)，剩下的文字才走 Markdown，
          // 否则下划线、星号、反斜杠会被 Markdown 规则抢走
          function inline(text) {
            var re = /\$([^$\n]+?)\$|\\\(([\s\S]+?)\\\)/g;
            var out = '', i = 0, m;
            while ((m = re.exec(text)) !== null) {
              if (m.index > i) out += fmt(text.slice(i, m.index));
              out += math(m[1] !== undefined ? m[1] : m[2], false);
              i = re.lastIndex;
            }
            if (i < text.length) out += fmt(text.slice(i));
            return out;
          }

          function fmt(s) {
            s = esc(s);
            s = s.replace(/\*\*([^*\n]+)\*\*/g, '<b>$1</b>');
            s = s.replace(/__([^_\n]+)__/g, '<b>$1</b>');
            s = s.replace(/`([^`\n]+)`/g, '<code>$1</code>');
            return s;
          }

          // 独立成行的公式先抽成占位符，免得它内部或前后的空行把段落切断
          var blocks = [];
          var body = raw.replace(/\$\$([\s\S]+?)\$\$|\\\[([\s\S]+?)\\\]/g,
            function (all, a, b) {
              blocks.push(math(a !== undefined ? a : b, true));
              return '\u0001B' + (blocks.length - 1) + '\u0001';
            });

          var html = '';
          var list = null;    // 'ul' | 'ol'
          var para = null;    // 正在累积的段落

          function closePara() {
            if (para !== null) { html += '<p>' + para + '</p>'; para = null; }
          }
          function closeList() {
            if (list !== null) { html += '</' + list + '>'; list = null; }
          }
          function closeAll() { closePara(); closeList(); }

          var lines = body.split('\n');
          for (var k = 0; k < lines.length; k++) {
            var line = lines[k].replace(/\s+$/, '');
            var t = line.trim();
            if (!t) { closeAll(); continue; }

            var blk = /^\u0001B(\d+)\u0001$/.exec(t);
            if (blk) { closeAll(); html += blocks[+blk[1]]; continue; }

            var md = /^#{1,6}\s+(.*)$/.exec(t);
            if (md) { closeAll(); html += '<h3>' + inline(md[1]) + '</h3>'; continue; }

            if (/^(-{3,}|\*{3,}|_{3,})$/.test(t)) { closeAll(); html += '<hr>'; continue; }

            md = /^[-*•·]\s+(.*)$/.exec(t);
            if (md) {
              closePara();
              if (list !== 'ul') { closeList(); html += '<ul>'; list = 'ul'; }
              html += '<li>' + inline(md[1]) + '</li>';
              continue;
            }

            md = /^\d{1,2}[.、．)]\s*(.+)$/.exec(t);
            if (md) {
              closePara();
              if (list !== 'ol') { closeList(); html += '<ol>'; list = 'ol'; }
              html += '<li>' + inline(md[1]) + '</li>';
              continue;
            }

            closeList();
            para = (para === null) ? inline(t) : (para + '<br>' + inline(t));
          }
          closeAll();

          document.getElementById('out').innerHTML = html;
        })();
        </script>
        </body>
        </html>
        """;
}
