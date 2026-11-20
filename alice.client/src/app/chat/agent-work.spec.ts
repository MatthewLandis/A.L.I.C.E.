import { AgentEvent, ChatMessage } from '../interfaces/interfaces';
import { applyAgentEvent, groupWork, toolSummary, withApprovalState } from './agent-work';

const empty: ChatMessage = { role: 'alice', text: '', time: new Date() };
const replay = (events: AgentEvent[]) => events.reduce(applyAgentEvent, empty);

describe('agent-work', () => {
  it('keeps narration, steps and changes in order', () => {
    const msg = replay([
      { type: 'narration', text: 'First I will read the CSS.' },
      { type: 'progress', text: 'Read chat.css' },
      { type: 'file_change', file: 'chat.css', added: 3, removed: 1, diff: '+ x' },
    ]);
    expect(msg.work?.map((w) => w.kind)).toEqual(['narration', 'step', 'file_change']);
  });

  it("shows Claude's second opinion on the reply (also when a saved chat is reopened)", () => {
    const msg = replay([
      { type: 'second_opinion', verdict: 'disagree', note: "I'd say basalt.",
        points: [{ claim: 'Granite is best', issue: 'Depends on use', severity: 'medium', howToCheck: 'Ask' }] },
    ]);
    expect(msg.secondOpinion?.verdict).toBe('disagree');
    expect(msg.secondOpinion?.note).toBe("I'd say basalt.");
    expect(msg.secondOpinion?.points.length).toBe(1);
    expect(msg.work).toBeUndefined(); // not part of Claude's coding timeline
  });

  it('keeps every tool ALICE used, in order, and sums them up on one line', () => {
    const msg = replay([
      { type: 'tool_use', tool: 'web_search', label: 'Web search' },
      { type: 'tool_use', tool: 'read_file', label: 'Read file', detail: 'ALICE.Server/Identity/ALICE.md' },
      { type: 'tool_use', tool: 'web_search', label: 'Web search' },
      { type: 'tool_use', tool: 'read_file', label: 'Read file', detail: 'ALICE.Server/Services/SelfFiles.cs' },
      { type: 'tool_use', tool: 'read_file', label: 'Read file', detail: 'ALICE.Server/Program.cs' },
      { type: 'tool_use', tool: 'consult_claude', label: 'Second opinion', detail: 'Claude: agree' },
    ]);
    expect(msg.tools?.length).toBe(6);
    expect(msg.tools?.[1].detail).toBe('ALICE.Server/Identity/ALICE.md');
    expect(toolSummary(msg.tools)).toBe('Web search ×2 · Read file ×3 · Second opinion');
    expect(msg.work).toBeUndefined(); // not part of Claude's coding timeline
  });

  it('has no tool summary when no tools were used', () => {
    expect(toolSummary(undefined)).toBe('');
  });

  it('replaces the checklist with each update', () => {
    const msg = replay([
      { type: 'checklist', items: [{ text: 'A', status: 'in_progress' }, { text: 'B', status: 'pending' }] },
      { type: 'checklist', items: [{ text: 'A', status: 'completed' }, { text: 'B', status: 'in_progress' }] },
    ]);
    expect(msg.checklist).toEqual([{ text: 'A', status: 'completed' }, { text: 'B', status: 'in_progress' }]);
  });

  it('groups back-to-back file changes like "Edited 2 files +21 −1"', () => {
    const groups = groupWork(replay([
      { type: 'file_change', file: 'chat.css', added: 20, removed: 1, diff: '' },
      { type: 'file_change', file: 'chat.html', added: 1, removed: 0, diff: '' },
      { type: 'file_change', file: 'chat.css', added: 0, removed: 0, diff: '' },   // same file again: still 2 files
      { type: 'progress', text: 'Running: npm test' },
      { type: 'file_change', file: 'chat.ts', added: 2, removed: 2, diff: '' },    // after a step: a new group
    ]).work);

    expect(groups.map((g) => g.kind)).toEqual(['changes', 'step', 'changes']);
    expect(groups[0]).toMatchObject({ kind: 'changes', files: ['chat.css', 'chat.html'], added: 21, removed: 1 });
    expect(groups[2]).toMatchObject({ files: ['chat.ts'], added: 2, removed: 2 });
  });

  it('tracks approval cards and their answers (also when replaying a saved chat)', () => {
    let msg = replay([
      { type: 'approval', id: 'a1', title: 'Edit chat.css', detail: '+ x', file: 'chat.css' },
      { type: 'approval', id: 'a2', title: 'Run a command', detail: 'npm test', file: null },
      { type: 'approval_done', id: 'a1', approved: true, allFile: true },
    ]);
    const cards = () => msg.work!.flatMap((w) => (w.kind === 'approval' ? [w.approval] : []));
    expect(cards().map((c) => c.state)).toEqual(['approved_file', 'waiting']);

    msg = withApprovalState(msg, 'a2', 'denied');
    expect(cards().map((c) => c.state)).toEqual(['approved_file', 'denied']);
  });
});
