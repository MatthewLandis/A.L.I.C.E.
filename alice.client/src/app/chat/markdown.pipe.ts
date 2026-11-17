import { Pipe, PipeTransform } from '@angular/core';
import { marked } from 'marked';

// Turns ALICE's Markdown (**bold**, lists, `code`, [links](...)) into HTML.
// Use it in HTML as:  <div [innerHTML]="msg.text | markdown"></div>
// Angular cleans anything bound to [innerHTML], so scripts or other unsafe HTML are removed.
@Pipe({ name: 'markdown' })
export class MarkdownPipe implements PipeTransform {
  transform(text: string): string {
    const html = marked.parse(text, { async: false }) as string;
    // Open links in a new tab, so clicking a source doesn't leave ALICE.
    return html.replaceAll('<a ', '<a target="_blank" rel="noopener" ');
  }
}
