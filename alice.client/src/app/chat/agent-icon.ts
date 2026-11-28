import { Component, input } from '@angular/core';
import { Agent } from '../interfaces/interfaces';

// A small line icon for each agent, drawn after their big pictures (public/images):
// A.L.I.C.E. = her sphere with its orbit and two cores, Claude = the stacked chips, D.E.W.E.Y. = his binders.
// The pictures themselves have far too much detail to read at this size.
// The lines use the text color around them (currentColor). Just decoration, so screen readers skip it.
//   <app-agent-icon agent="dewey" />
@Component({
  selector: 'app-agent-icon',
  template: `
    <svg viewBox="0 0 32 32" fill="none" stroke="currentColor" stroke-width="1.4"
         stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
      @switch (agent()) {
        @case ('alice') {
          <circle cx="16" cy="16" r="9" />
          <ellipse cx="16" cy="16" rx="15" ry="5" transform="rotate(-28 16 16)" />
          <circle cx="13" cy="15" r="1.7" fill="currentColor" stroke="none" />
          <circle cx="19" cy="18" r="1.7" fill="currentColor" stroke="none" />
        }
        @case ('claude') {
          <path d="M16 3 29 10 16 17 3 10Z" />
          <path d="M16 7.5 20.5 10 16 12.5 11.5 10Z" />
          <path d="M3 16 16 23 29 16" />
          <path d="M3 22 16 29 29 22" />
        }
        @case ('dewey') {
          <path d="M2 28H30" />
          <path d="M4 8H9V28H4Z" />
          <path d="M9 5H14V28H9Z" />
          <path d="M14 10H19V28H14Z" />
          <path d="M20.5 10.5 25 9 30 26.5 25.5 28Z" />
          <path d="M5.5 12H7.5M10.5 9H12.5M15.5 14H17.5" />
        }
      }
    </svg>
  `,
  styles: `
    :host { display: inline-flex; flex: none; width: 28px; height: 28px; }
    svg { width: 100%; height: 100%; }
  `,
})
export class AgentIcon {
  readonly agent = input.required<Agent>();
}
