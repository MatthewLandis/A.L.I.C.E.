export interface ChatResponse {
  conversationId: number;
  reply: string;
}

export interface ChatMessage {
  role: 'user' | 'alice';
  text: string;
  time: Date;
}
