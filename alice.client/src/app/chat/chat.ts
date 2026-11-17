import { Component, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common'; // step 1: bring DatePipe into this file
import { FormsModule } from '@angular/forms'; // gives <form> the (ngSubmit) event, which stops the page reload
import { finalize } from 'rxjs';
import { ChatService } from './chat.service';
import { ChatMessage } from '../interfaces/interfaces';

@Component({
  selector: 'app-chat',
  imports: [DatePipe, FormsModule], // step 2: hands them to the HTML. DatePipe is for {{ msg.time | date }}
  templateUrl: './chat.html',
  styleUrl: './chat.css',
})
export class Chat {
  private readonly chat = inject(ChatService); //connects to ChatService

  readonly messages = signal<ChatMessage[]>([]);
  readonly draft = signal('');
  readonly sending = signal(false);
  readonly conversationId = signal<number | null>(null); // set by the server after the first message

  send() {
    const text = this.draft().trim();
    if (!text || this.sending()) return;

    this.addMessage('user', text);
    this.draft.set('');
    this.sending.set(true);

    this.chat.send(this.conversationId(), text)
      .pipe(finalize(() => this.sending.set(false))) // runs once at the end, success or failure
      .subscribe({
        next: (res) => {
          this.conversationId.set(res.conversationId);
          this.addMessage('alice', res.reply, res.imageUrl);
        },
        error: (err) => console.log(err),
      });
  }

  private addMessage(role: ChatMessage['role'], text: string, imageUrl?: string | null) {
    this.messages.update((m) => [...m, { role, text, imageUrl, time: new Date() }]);
  }
}
