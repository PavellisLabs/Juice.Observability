// blankLiterals(text): the C# text with the inside of every string, char and comment replaced by spaces (newlines kept, so line numbers hold),
// leaving the code between them. Handles "..", @"..", $"..", $@"..", @$"..", raw """..""" (any number of quotes, $-prefixed too), '.', // and /* */.
// An interpolation hole {expr} is code again, with its own nested strings. make-baseline.mjs counts braces on the result, so a "}" in a literal or a
// comment can't close a class early.
export function blankLiterals(src) {
  const n = src.length; let out = ''; let i = 0;
  const blank = c => (c === '\n' || c === '\r' ? c : ' ');
  // modes: { k: 'code', depth } | { k: 'str', verbatim, interp, raw (quote count, 0 = none), dollars }
  const stack = [{ k: 'code', depth: 0 }];
  while (i < n) {
    const m = stack[stack.length - 1]; const c = src[i];
    if (m.k === 'code') {
      if (c === '/' && src[i + 1] === '/') { while (i < n && src[i] !== '\n') { out += blank(src[i]); i++; } continue; }
      if (c === '/' && src[i + 1] === '*') {
        const e = src.indexOf('*/', i + 2); const end = e < 0 ? n : e + 2;
        for (; i < end; i++) out += blank(src[i]); continue;
      }
      if (c === "'") {
        out += c; i++;
        while (i < n && src[i] !== "'" && src[i] !== '\n') { if (src[i] === '\\') { out += ' '; i++; } out += blank(src[i] ?? ''); i++; }
        if (src[i] === "'") { out += "'"; i++; }
        continue;
      }
      // a string start: [$|@]* then "
      if (c === '"' || ((c === '$' || c === '@') && /^[$@]+"/.test(src.slice(i, i + 12)))) {
        let j = i, dollars = 0, verbatim = false;
        while (src[j] === '$' || src[j] === '@') { if (src[j] === '$') dollars++; else verbatim = true; j++; }
        let q = 0; while (src[j + q] === '"') q++;
        const raw = !verbatim && q >= 3 ? q : 0;
        const q1 = raw ? q : 1;
        out += src.slice(i, j) + '"'.repeat(q1); i = j + q1;
        if (!raw && q === 2 && !verbatim) { out += '"'; i++; continue; } // "" is the empty string
        stack.push({ k: 'str', verbatim, interp: dollars > 0, raw, dollars });
        continue;
      }
      if (c === '{') m.depth++;
      else if (c === '}') {
        if (m.depth === 0 && stack.length > 1) { stack.pop(); out += ' '; i++; continue; } // end of an interpolation hole
        m.depth--;
      }
      out += c; i++; continue;
    }
    // inside a string
    if (m.raw) {
      if (c === '"') {
        let q = 0; while (src[i + q] === '"') q++;
        if (q >= m.raw) { out += '"'.repeat(m.raw); out += ' '.repeat(q - m.raw); i += q; stack.pop(); continue; }
        out += ' '.repeat(q); i += q; continue;
      }
      if (m.interp && c === '{') {
        let b = 0; while (src[i + b] === '{') b++;
        if (b >= m.dollars) { out += ' '.repeat(b - m.dollars); out += ' '.repeat(m.dollars); i += b; stack.push({ k: 'code', depth: 0 }); continue; }
        out += ' '.repeat(b); i += b; continue;
      }
      out += blank(c); i++; continue;
    }
    if (c === '"') {
      if (m.verbatim && src[i + 1] === '"') { out += '  '; i += 2; continue; }
      out += '"'; i++; stack.pop(); continue;
    }
    if (c === '\\' &&!m.verbatim) { out += ' ' + blank(src[i + 1] ?? ''); i += 2; continue; }
    if (m.interp && c === '{') {
      if (src[i + 1] === '{') { out += '  '; i += 2; continue; }
      out += ' '; i++; stack.push({ k: 'code', depth: 0 }); continue;
    }
    if (m.interp && c === '}' && src[i + 1] === '}') { out += '  '; i += 2; continue; }
    if (c === '\n' && !m.verbatim) { stack.pop(); out += c; i++; continue; } // an unterminated plain string ends at the line
    out += blank(c); i++;
  }
  return out;
}
