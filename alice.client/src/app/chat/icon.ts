import { Component, input } from '@angular/core';

// The small line icons on buttons (Copy, Edit, Delete…), in the same style as the agents' icons (agent-icon.ts).
// Each one is a list of SVG paths: to add an icon, add its name and paths here.
const ICONS = {
  copy: ['M9 9H20V20H9Z', 'M5 15H4V4H15V5'],
  save: ['M12 4V15M7 10 12 15 17 10', 'M4 20H20'],
  close: ['M6 6 18 18M18 6 6 18'],
  redo: ['M20 12A8 8 0 1 1 17.5 6.2L20 8.5', 'M20 3.5V8.5H15'],
  undo: ['M9 5 4 10 9 15', 'M4 10H14A5 5 0 0 1 14 20H10'],
  like: ['M3 11H7V21H3Z', 'M7 11 11 3C13 3 14 4.5 13.7 6.2L13 10H18.5C20 10 21 11.3 20.7 12.7L19.3 19C19 20.2 18 21 16.8 21H7'],
  pencil: ['M4 20 5 15.5 16.5 4 20 7.5 8.5 19Z', 'M14 6.5 17.5 10'],
  trash: ['M4 7H20M9 7V4H15V7', 'M6 7 7 20H17L18 7', 'M10 11V16M14 11V16'],
  file: ['M6 3H14L19 8V21H6Z', 'M14 3V8H19'],
  // Temporary: a speech bubble with a dashed outline, because it won't be kept.
  temporary: ['M7.5 18.2 4 20 5 16A8 8 0 0 1 4 12', 'M5.2 7.8A8 8 0 0 1 8.5 4.8', 'M12 4A8 8 0 0 1 15.8 5',
    'M18.6 7.5A8 8 0 0 1 20 11.5', 'M19.3 15.2A8 8 0 0 1 16.8 18.4', 'M13.5 19.9A8 8 0 0 1 10 19.7'],
};

export type IconName = keyof typeof ICONS; // 'copy' | 'save' | 'close' | …

// It's as big as the text around it, and uses its color (currentColor).
// Just decoration, so screen readers skip it: a button with only an icon needs an aria-label.
//   <app-icon name="copy" />
@Component({
  selector: 'app-icon',
  template: `
    <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"
         stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
      @for (path of paths[name()]; track path) {
      <path [attr.d]="path" />
      }
    </svg>
  `,
  styles: `
    :host { display: inline-block; flex: none; width: 1.25em; height: 1.25em; vertical-align: -0.25em; }
    svg { display: block; width: 100%; height: 100%; }
  `,
})
export class Icon {
  readonly name = input.required<IconName>();
  readonly paths = ICONS;
}
