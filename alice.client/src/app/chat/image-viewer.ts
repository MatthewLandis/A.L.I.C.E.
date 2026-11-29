import { Component, input, output, signal } from '@angular/core';
import { Icon } from './icon';

// An image to show full screen: where it is, and the file name to use when you save it.
export interface ViewedImage {
  url: string;
  name: string;
}

// Full-screen image viewer: the picture as big as fits, with Copy, Save and Close.
// Esc, the × button, or clicking the dark background closes it.
// Use it in HTML as:  <app-image-viewer [image]="img" (closed)="..." />
@Component({
  selector: 'app-image-viewer',
  imports: [Icon],
  templateUrl: './image-viewer.html',
  styleUrl: './image-viewer.css',
  host: { '(document:keydown.escape)': 'closed.emit()' },
})
export class ImageViewer {
  readonly image = input.required<ViewedImage>();
  readonly closed = output<void>();

  readonly status = signal(''); // "Copied ✓" or why it failed

  async copy() {
    try {
      // The clipboard only accepts PNG pictures, and ALICE's images are WebP, so convert first.
      // The write starts right away with a "promise" of the PNG: browsers only allow clipboard writes
      // during the click itself, and downloading + converting takes a moment.
      const png = fetch(this.image().url)
        .then((r) => r.blob())
        .then((blob) => (blob.type === 'image/png' ? blob : toPng(blob)));
      await navigator.clipboard.write([new ClipboardItem({ 'image/png': png })]);
      this.status.set('Copied ✓');
    } catch {
      this.status.set("Couldn't copy. Try Save instead.");
    }
    setTimeout(() => this.status.set(''), 2000);
  }
}

// Draws the picture onto an invisible canvas and reads it back as a PNG.
async function toPng(blob: Blob): Promise<Blob> {
  const bitmap = await createImageBitmap(blob);
  const canvas = document.createElement('canvas');
  canvas.width = bitmap.width;
  canvas.height = bitmap.height;
  canvas.getContext('2d')!.drawImage(bitmap, 0, 0);
  return new Promise((resolve, reject) =>
    canvas.toBlob((png) => (png ? resolve(png) : reject(new Error('PNG conversion failed'))), 'image/png'),
  );
}
