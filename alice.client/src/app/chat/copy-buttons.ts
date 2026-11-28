import { Directive, ElementRef, OnDestroy, OnInit, inject } from '@angular/core';

// Adds a "Copy" button to every code block in a reply:  <div [innerHTML]="…" copyButtons></div>
//
// Why a directive: Angular removes <button> from [innerHTML] (for safety), so the buttons are added
// afterwards. The reply's HTML is replaced often (while ALICE is still writing), so a MutationObserver
// ("tell me when the content changes") adds buttons to any new code blocks.
@Directive({ selector: '[copyButtons]' })
export class CopyButtons implements OnInit, OnDestroy {
  private readonly host = inject(ElementRef<HTMLElement>).nativeElement as HTMLElement;
  private readonly observer = new MutationObserver(() => this.addButtons());

  ngOnInit() {
    this.addButtons();
    this.observer.observe(this.host, { childList: true, subtree: true });
    this.host.addEventListener('click', this.onClick);
  }

  ngOnDestroy() {
    this.observer.disconnect();
    this.host.removeEventListener('click', this.onClick);
  }

  // Wraps each <pre> in <div class="code-block"> together with a Copy button (once).
  private addButtons() {
    for (const pre of Array.from(this.host.querySelectorAll('pre'))) {
      if (pre.parentElement?.classList.contains('code-block')) continue;
      const block = document.createElement('div');
      block.className = 'code-block';
      const button = document.createElement('button');
      button.type = 'button';
      button.className = 'copy-code';
      button.textContent = 'Copy';
      button.setAttribute('aria-label', 'Copy code');
      pre.replaceWith(block);
      block.append(button, pre);
    }
  }

  // One click listener for the whole reply ("event delegation"): was it a Copy button?
  private readonly onClick = (event: MouseEvent) => {
    const button = (event.target as HTMLElement).closest<HTMLButtonElement>('.copy-code');
    const code = button?.parentElement?.querySelector('pre')?.textContent;
    if (!button || code == null) return;
    copyText(code).then((ok) => flash(button, ok ? 'Copied ✓' : "Couldn't copy"));
  };
}

// Copies text to the clipboard; true if it worked. Tries the modern way first, then the classic one
// (select the text in a hidden box and "copy"), which works where the modern way is blocked.
export async function copyText(text: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    const box = document.createElement('textarea');
    box.value = text;
    box.style.position = 'fixed'; // off screen, without scrolling the page
    box.style.opacity = '0';
    document.body.append(box);
    box.select();
    try {
      return document.execCommand('copy'); // old, but still supported everywhere
    } catch {
      return false;
    } finally {
      box.remove();
    }
  }
}

// Shows a short message on the button, then puts "Copy" back.
function flash(button: HTMLButtonElement, text: string) {
  button.textContent = text;
  setTimeout(() => (button.textContent = 'Copy'), 1500);
}
