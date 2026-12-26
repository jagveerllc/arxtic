import { dragHandleFollowKey, followingDragHandle } from './drag-handle';
import { testEditor } from '../testing';

/** Stands in for the browser's ResizeObserver: the test says when a watched element changed size. */
class FakeResizeObserver {
  static last: FakeResizeObserver | null = null;
  readonly watched: Element[] = [];
  disconnected = false;
  constructor(private readonly callback: ResizeObserverCallback) {
    FakeResizeObserver.last = this;
  }
  observe(element: Element): void {
    this.watched.push(element);
  }
  unobserve(): void {
    // Not used.
  }
  disconnect(): void {
    this.disconnected = true;
  }
  resize(): void {
    this.callback([], this as unknown as ResizeObserver);
  }
}

describe('followingDragHandle', () => {
  const original = globalThis.ResizeObserver;
  beforeEach(() => {
    globalThis.ResizeObserver = FakeResizeObserver as unknown as typeof ResizeObserver;
    vi.spyOn(globalThis, 'requestAnimationFrame').mockImplementation((callback) => {
      callback(0);
      return 1;
    });
  });
  afterEach(() => {
    globalThis.ResizeObserver = original;
    vi.restoreAllMocks();
  });

  function setup() {
    const column = document.createElement('div');
    document.body.append(column);
    const editor = testEditor('First block\n\nSecond block', { extensions: followingDragHandle() });
    column.append(editor.options.element as HTMLElement);
    // The page moves the editor into place after the view exists: the next update watches its new surroundings.
    editor.view.dispatch(editor.state.tr);
    const handle = document.querySelector<HTMLElement>('.editor-drag-handle')!;
    const observer = FakeResizeObserver.last!;
    return { editor, column, handle, observer };
  }

  /** The handle as the drag handle plugin leaves it after the pointer reached the block at `pos`. */
  function hover(editor: ReturnType<typeof setup>['editor'], handle: HTMLElement, pos: number) {
    const options = editor.extensionManager.extensions.find((e) => e.name === 'dragHandle')!
      .options as {
      onNodeChange: (change: unknown) => void;
    };
    options.onNodeChange({ editor, node: editor.state.doc.nodeAt(pos), pos });
    Object.assign(handle.style, {
      visibility: '',
      position: 'absolute',
      left: '-500px',
      top: '-500px',
    });
  }

  it('watches the editor and everything around it, including where the page moved it', () => {
    const { editor, column, observer } = setup();
    expect(editor.view.state.plugins.some((p) => p.spec.key === dragHandleFollowKey)).toBe(true);
    expect(observer.watched).toContain(editor.view.dom);
    expect(observer.watched).toContain(column);
    expect(observer.watched).toContain(document.body);
    editor.destroy();
    expect(observer.disconnected).toBe(true);
  });

  it('puts a visible handle back beside its block when the layout moves', async () => {
    const { editor, handle, observer } = setup();
    const second = editor.state.doc.child(0).nodeSize;
    hover(editor, handle, second);
    const block = editor.view.nodeDOM(second) as HTMLElement;
    block.getBoundingClientRect = () => new DOMRect(300, 120, 400, 24);
    observer.resize();
    await vi.waitFor(() => expect(handle.style.left).not.toBe('-500px'));
    expect(handle.style.top).not.toBe('-500px');
    editor.destroy();
  });

  it('leaves a hidden handle alone', async () => {
    const { editor, handle, observer } = setup();
    hover(editor, handle, 0);
    handle.style.visibility = 'hidden';
    observer.resize();
    await new Promise((r) => setTimeout(r, 0));
    expect(handle.style.left).toBe('-500px');
    editor.destroy();
  });
});
