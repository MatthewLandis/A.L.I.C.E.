export interface ChatResponse {
  conversationId: number;
  reply: string;
  imageUrl: string | null; // set when ALICE created an image
}

export interface ChatMessage {
  role: 'user' | 'alice';
  text: string;
  time: Date;
  imageUrl?: string | null; // ? = optional: only some messages have an image
}
