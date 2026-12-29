// Safe, pure-DOM Markdown renderer for untrusted Agent output.
// Security guarantees:
// - Never uses innerHTML / outerHTML / insertAdjacentHTML / document.write.
// - All text is inserted via textContent / createTextNode, so raw HTML tags
//   (<script>, <img onerror=...>, <svg>, <iframe>, etc.) render strictly as literal text.
// - Rejects javascript:, data:, vbscript:, file:, and non-http(s) URLs.
// - Allowed http(s) links are rendered as non-navigating copyable spans so WebView2
//   never navigates away from the local application origin.

export function escapeHtml(input) {
  return String(input ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

export function isSafeHttpUrl(rawUrl) {
  if (typeof rawUrl !== 'string') return false;
  const trimmed = rawUrl.trim();
  if (!trimmed || trimmed.length > 2048) return false;
  // Reject control characters or whitespace embedded in scheme/URL
  if (/[\u0000-\u001F\u007F\s]/.test(trimmed)) return false;
  try {
    const parsed = new URL(trimmed);
    return parsed.protocol === 'https:' || parsed.protocol === 'http:';
  } catch {
    return false;
  }
}

export function renderSafeMarkdown(markdown, { copyLabel = 'Copy', copiedLabel = 'Copied', onCopy = null } = {}) {
  const frag = document.createDocumentFragment();
  const source = String(markdown ?? '').replace(/\r\n?/g, '\n');
  if (!source) return frag;

  const lines = source.split('\n');
  let i = 0;

  while (i < lines.length) {
    const line = lines[i];

    // Skip blank lines
    if (/^\s*$/.test(line)) {
      i++;
      continue;
    }

    // Fenced code block: ```lang
    const fenceMatch = line.match(/^\s*```([A-Za-z0-9_+#.-]{0,32})?\s*$/);
    if (fenceMatch) {
      const lang = (fenceMatch[1] || '').trim();
      const codeLines = [];
      i++;
      while (i < lines.length && !/^\s*```\s*$/.test(lines[i])) {
        codeLines.push(lines[i]);
        i++;
      }
      if (i < lines.length && /^\s*```\s*$/.test(lines[i])) {
        i++;
      }
      frag.append(buildCodeBlock(codeLines.join('\n'), lang, copyLabel, copiedLabel, onCopy));
      continue;
    }

    // Headings (# .. ####)
    const headingMatch = line.match(/^\s*(#{1,4})\s+(.+?)\s*#*$/);
    if (headingMatch) {
      const level = Math.min(4, headingMatch[1].length);
      const tag = `h${Math.min(6, level + 2)}`; // h3..h6 inside panel
      const el = document.createElement(tag);
      el.className = `agent-md-h agent-md-h${level}`;
      appendInlineNodes(el, headingMatch[2], onCopy);
      frag.append(el);
      i++;
      continue;
    }

    // Horizontal rule
    if (/^\s*(?:---+|\*\*\*+|___+)\s*$/.test(line)) {
      const hr = document.createElement('hr');
      hr.className = 'agent-md-hr';
      frag.append(hr);
      i++;
      continue;
    }

    // Blockquote (> ...)
    if (/^\s*>\s?/.test(line)) {
      const quoteLines = [];
      while (i < lines.length && /^\s*>\s?/.test(lines[i])) {
        quoteLines.push(lines[i].replace(/^\s*>\s?/, ''));
        i++;
      }
      const bq = document.createElement('blockquote');
      bq.className = 'agent-md-quote';
      for (let q = 0; q < quoteLines.length; q++) {
        if (q > 0) bq.append(document.createElement('br'));
        appendInlineNodes(bq, quoteLines[q], onCopy);
      }
      frag.append(bq);
      continue;
    }

    // Unordered list (- , * , + )
    if (/^\s*[-*+]\s+/.test(line)) {
      const ul = document.createElement('ul');
      ul.className = 'agent-md-list';
      while (i < lines.length && /^\s*[-*+]\s+/.test(lines[i])) {
        const li = document.createElement('li');
        appendInlineNodes(li, lines[i].replace(/^\s*[-*+]\s+/, ''), onCopy);
        ul.append(li);
        i++;
      }
      frag.append(ul);
      continue;
    }

    // Ordered list (1. )
    if (/^\s*\d+\.\s+/.test(line)) {
      const ol = document.createElement('ol');
      ol.className = 'agent-md-list agent-md-olist';
      while (i < lines.length && /^\s*\d+\.\s+/.test(lines[i])) {
        const li = document.createElement('li');
        appendInlineNodes(li, lines[i].replace(/^\s*\d+\.\s+/, ''), onCopy);
        ol.append(li);
        i++;
      }
      frag.append(ol);
      continue;
    }

    // Paragraph (consume consecutive non-block lines)
    const paraLines = [];
    while (
      i < lines.length &&
      !/^\s*$/.test(lines[i]) &&
      !/^\s*```/.test(lines[i]) &&
      !/^\s*#{1,4}\s+/.test(lines[i]) &&
      !/^\s*(?:---+|\*\*\*+|___+)\s*$/.test(lines[i]) &&
      !/^\s*>\s?/.test(lines[i]) &&
      !/^\s*[-*+]\s+/.test(lines[i]) &&
      !/^\s*\d+\.\s+/.test(lines[i])
    ) {
      paraLines.push(lines[i]);
      i++;
    }
    const p = document.createElement('p');
    p.className = 'agent-md-p';
    for (let k = 0; k < paraLines.length; k++) {
      if (k > 0) p.append(document.createElement('br'));
      appendInlineNodes(p, paraLines[k], onCopy);
    }
    frag.append(p);
  }

  return frag;
}

function buildCodeBlock(codeText, lang, copyLabel, copiedLabel, onCopy) {
  const wrap = document.createElement('div');
  wrap.className = 'agent-md-codeblock';

  const header = document.createElement('div');
  header.className = 'agent-md-code-header';

  const langSpan = document.createElement('span');
  langSpan.className = 'agent-md-code-lang';
  langSpan.textContent = lang || 'text';

  const copyBtn = document.createElement('button');
  copyBtn.type = 'button';
  copyBtn.className = 'quiet agent-md-copy';
  copyBtn.textContent = copyLabel;
  copyBtn.addEventListener('click', () => {
    const doCopy = onCopy
      ? Promise.resolve(onCopy(codeText))
      : (navigator.clipboard?.writeText ? navigator.clipboard.writeText(codeText) : Promise.resolve());
    void doCopy.then(() => {
      copyBtn.textContent = copiedLabel;
      setTimeout(() => {
        if (copyBtn.isConnected) copyBtn.textContent = copyLabel;
      }, 1500);
    }).catch(() => {});
  });

  header.append(langSpan, copyBtn);

  const pre = document.createElement('pre');
  pre.className = 'agent-md-pre';
  const code = document.createElement('code');
  code.textContent = codeText;
  pre.append(code);

  wrap.append(header, pre);
  return wrap;
}

// Inline token scanner: handles `code`, **bold**, __bold__, *italic*, ~~strike~~, [label](url).
// Never evaluates HTML; any unmatched delimiter or unsafe URL becomes plain textNode.
const INLINE_PATTERN_SOURCE = '(`[^`\\n]+`|\\*\\*[^*\\n]+?\\*\\*|__[^_\\n]+?__|~~[^~\\n]+?~~|\\*[^*\\n]+?\\*|\\[[^\\]\\n]+\\]\\([^)\\n]+\\))';
const MAX_INLINE_DEPTH = 4;

function appendInlineNodes(parent, text, onCopy, depth = 0) {
  const str = String(text ?? '');
  if (depth >= MAX_INLINE_DEPTH) {
    parent.append(document.createTextNode(str));
    return;
  }
  const regex = new RegExp(INLINE_PATTERN_SOURCE, 'g');
  let lastIndex = 0;

  let match;
  while ((match = regex.exec(str)) !== null) {
    if (match.index > lastIndex) {
      parent.append(document.createTextNode(str.slice(lastIndex, match.index)));
    }
    const token = match[0];

    if (token.startsWith('`') && token.endsWith('`') && token.length >= 2) {
      const code = document.createElement('code');
      code.className = 'agent-md-inline-code';
      code.textContent = token.slice(1, -1);
      parent.append(code);
    } else if ((token.startsWith('**') && token.endsWith('**')) || (token.startsWith('__') && token.endsWith('__'))) {
      const strong = document.createElement('strong');
      appendInlineNodes(strong, token.slice(2, -2), onCopy, depth + 1);
      parent.append(strong);
    } else if (token.startsWith('~~') && token.endsWith('~~')) {
      const del = document.createElement('del');
      appendInlineNodes(del, token.slice(2, -2), onCopy, depth + 1);
      parent.append(del);
    } else if (token.startsWith('*') && token.endsWith('*') && token.length >= 3) {
      const em = document.createElement('em');
      appendInlineNodes(em, token.slice(1, -1), onCopy, depth + 1);
      parent.append(em);
    } else if (token.startsWith('[')) {
      const linkMatch = token.match(/^\[([^\]\n]+)\]\(([^)\n]+)\)$/);
      if (linkMatch) {
        const [, label, rawUrl] = linkMatch;
        if (isSafeHttpUrl(rawUrl)) {
          const span = document.createElement('span');
          span.className = 'agent-md-link';
          span.setAttribute('role', 'button');
          span.tabIndex = 0;
          span.title = rawUrl.trim();
          span.textContent = label;
          const copyUrl = () => {
            if (onCopy) onCopy(rawUrl.trim());
            else void navigator.clipboard?.writeText?.(rawUrl.trim()).catch(() => {});
          };
          span.addEventListener('click', copyUrl);
          span.addEventListener('keydown', (e) => {
            if (e.key === 'Enter' || e.key === ' ') {
              e.preventDefault();
              copyUrl();
            }
          });
          parent.append(span);
        } else {
          // Unsafe URL (e.g. javascript:, data:, file:): strip link interactivity, emit plain text only.
          parent.append(document.createTextNode(label));
        }
      } else {
        parent.append(document.createTextNode(token));
      }
    } else {
      parent.append(document.createTextNode(token));
    }

    lastIndex = regex.lastIndex;
  }

  if (lastIndex < str.length) {
    parent.append(document.createTextNode(str.slice(lastIndex)));
  }
}
