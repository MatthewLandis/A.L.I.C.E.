import { TestBed } from '@angular/core/testing';
import { ImageViewer } from './image-viewer';

describe('ImageViewer', () => {
  function create() {
    const fixture = TestBed.createComponent(ImageViewer);
    fixture.componentRef.setInput('image', { url: '/api/images/12', name: 'alice-image-12.webp' });
    fixture.detectChanges();
    let closed = 0;
    fixture.componentInstance.closed.subscribe(() => closed++);
    return { fixture, el: fixture.nativeElement as HTMLElement, closedCount: () => closed };
  }

  it('shows the image with a Save link that downloads it under its name', () => {
    const { el } = create();
    expect(el.querySelector('img')!.getAttribute('src')).toBe('/api/images/12');
    const save = el.querySelector('a.button')!;
    expect(save.getAttribute('href')).toBe('/api/images/12');
    expect(save.getAttribute('download')).toBe('alice-image-12.webp');
  });

  it('closes on Esc, the close button, or the background, but not on the picture', () => {
    const { el, closedCount } = create();

    (el.querySelector('img') as HTMLElement).click();
    expect(closedCount()).toBe(0);

    (el.querySelector('.backdrop') as HTMLElement).click();
    expect(closedCount()).toBe(1);

    (el.querySelector('button[aria-label="Close"]') as HTMLElement).click();
    expect(closedCount()).toBe(2);

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(closedCount()).toBe(3);
  });
});
