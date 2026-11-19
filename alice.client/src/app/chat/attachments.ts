import { PendingAttachment } from '../interfaces/interfaces';

// What you can attach (the server checks the same rules again — see AttachmentRules.cs).
export const MAX_ATTACHMENTS = 5;
const MB = 1024 * 1024;
const IMAGE_TYPES = ['image/png', 'image/jpeg', 'image/webp', 'image/gif'];
const TEXT_ENDINGS = ['.txt', '.md', '.csv', '.json', '.xml', '.yml', '.yaml', '.log', '.ini', '.toml',
  '.cs', '.ts', '.js', '.html', '.css', '.scss', '.py', '.sql', '.sh', '.ps1', '.csproj', '.slnx'];

// For the file picker: which files it offers.
export const ACCEPTED_FILES = [...IMAGE_TYPES, 'application/pdf', ...TEXT_ENDINGS].join(',');

// The size limit for this kind of file in bytes, or 0 if it can't be attached at all.
export function sizeLimit(name: string, type: string): number {
  if (IMAGE_TYPES.includes(type)) return 10 * MB;
  if (type === 'application/pdf') return 20 * MB;
  const ending = name.slice(name.lastIndexOf('.')).toLowerCase();
  if (type.startsWith('text/') || TEXT_ENDINGS.includes(ending)) return 0.5 * MB;
  return 0;
}

// Why a file can't be added (or null if it can). `alreadyPending` = how many are waiting already.
export function rejectReason(file: File, alreadyPending: number): string | null {
  if (alreadyPending >= MAX_ATTACHMENTS) return `You can attach at most ${MAX_ATTACHMENTS} files per message.`;
  const limit = sizeLimit(file.name, file.type);
  if (limit === 0) return `"${file.name}" can't be attached: only images, PDFs, and text or code files.`;
  if (file.size > limit) return `"${file.name}" is too big (limit ${limit / MB} MB).`;
  return null;
}

// Reads a file into memory as a "data:" URL (e.g. "data:image/png;base64,iVBOR…") and splits out the base64 part.
export function readFile(file: File): Promise<PendingAttachment> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => {
      const dataUrl = String(reader.result);
      resolve({
        name: file.name || 'pasted-image.png',   // a pasted screenshot has no name
        contentType: file.type || 'application/octet-stream',
        base64: dataUrl.slice(dataUrl.indexOf(',') + 1),
        dataUrl,
      });
    };
    reader.onerror = () => reject(reader.error);
    reader.readAsDataURL(file);
  });
}
