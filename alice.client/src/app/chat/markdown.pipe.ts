import { Pipe, PipeTransform } from '@angular/core';
import { Marked } from 'marked';
import hljs from 'highlight.js/lib/core';
// Only the languages ALICE's chats use (each one adds size to the app). Add more here if needed.
import bash from 'highlight.js/lib/languages/bash';
import csharp from 'highlight.js/lib/languages/csharp';
import css from 'highlight.js/lib/languages/css';
import javascript from 'highlight.js/lib/languages/javascript';
import json from 'highlight.js/lib/languages/json';
import markdown from 'highlight.js/lib/languages/markdown';
import powershell from 'highlight.js/lib/languages/powershell';
import python from 'highlight.js/lib/languages/python';
import scss from 'highlight.js/lib/languages/scss';
import sql from 'highlight.js/lib/languages/sql';
import typescript from 'highlight.js/lib/languages/typescript';
import xml from 'highlight.js/lib/languages/xml'; // also HTML
import yaml from 'highlight.js/lib/languages/yaml';

hljs.registerLanguage('bash', bash);
hljs.registerLanguage('csharp', csharp);
hljs.registerLanguage('css', css);
hljs.registerLanguage('javascript', javascript);
hljs.registerLanguage('json', json);
hljs.registerLanguage('markdown', markdown);
hljs.registerLanguage('powershell', powershell);
hljs.registerLanguage('python', python);
hljs.registerLanguage('scss', scss);
hljs.registerLanguage('sql', sql);
hljs.registerLanguage('typescript', typescript);
hljs.registerLanguage('xml', xml);
hljs.registerLanguage('yaml', yaml);

// Text inside the code block must not be read as HTML ("<div>" in code is shown, not made into a div).
const escapeHtml = (s: string) => s.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');

// Code blocks get colors: highlight.js wraps each part in <span class="hljs-keyword">…</span> and so on,
// and styles.css gives those classes their colors. ```ts, ```cs, ```html… pick the language;
// without one, a block is left plain (guessing often picks the wrong language).
const markedWithColors = new Marked({
  renderer: {
    code({ text, lang }) {
      const language = (lang ?? '').trim().split(/\s/)[0].toLowerCase();
      const colored = language && hljs.getLanguage(language)
        ? hljs.highlight(text, { language, ignoreIllegals: true }).value
        : escapeHtml(text);
      return `<pre><code class="hljs">${colored}</code></pre>\n`;
    },
  },
});

// Turns ALICE's Markdown (**bold**, lists, `code`, [links](...)) into HTML.
// Use it in HTML as:  <div [innerHTML]="msg.text | markdown"></div>
// Angular cleans anything bound to [innerHTML], so scripts or other unsafe HTML are removed.
@Pipe({ name: 'markdown' })
export class MarkdownPipe implements PipeTransform {
  transform(text: string): string {
    const html = markedWithColors.parse(text, { async: false }) as string;
    // Open links in a new tab, so clicking a source doesn't leave ALICE.
    return html.replaceAll('<a ', '<a target="_blank" rel="noopener" ');
  }
}
