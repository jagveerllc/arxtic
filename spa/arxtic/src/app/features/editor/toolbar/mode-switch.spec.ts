import { TestBed } from '@angular/core/testing';
import { ModeSwitchComponent, type EditorMode } from './mode-switch';

async function render(mode: EditorMode = 'editing', canEdit = true) {
  TestBed.configureTestingModule({ imports: [ModeSwitchComponent] });
  const fixture = TestBed.createComponent(ModeSwitchComponent);
  fixture.componentRef.setInput('mode', mode);
  fixture.componentRef.setInput('canEdit', canEdit);
  const changed: EditorMode[] = [];
  fixture.componentInstance.changed.subscribe((m) => changed.push(m));
  document.body.append(fixture.nativeElement as HTMLElement);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r, 0));
    fixture.detectChanges();
  };
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  const q = <T extends Element = HTMLElement>(id: string) =>
    element.querySelector<T>(`[data-testid="${id}"]`);
  return { fixture, element, q, settle, changed };
}

describe('ModeSwitchComponent', () => {
  afterEach(() => {
    TestBed.resetTestingModule();
    document.body.innerHTML = '';
  });

  it('is a menu button with radio items, the current mode checked', async () => {
    const view = await render('suggesting');
    const button = view.q<HTMLButtonElement>('mode-switch')!;
    expect(button.getAttribute('aria-haspopup')).toBe('menu');
    expect(button.getAttribute('aria-expanded')).toBe('false');
    expect(button.getAttribute('aria-label')).toBe('Mode: Suggesting');
    expect(button.classList).toContain('is-suggesting');
    button.click();
    await view.settle();
    expect(button.getAttribute('aria-expanded')).toBe('true');
    const items = Array.from(view.element.querySelectorAll<HTMLElement>('[role="menuitemradio"]'));
    expect(items.map((i) => i.getAttribute('aria-checked'))).toEqual(['false', 'true', 'false']);
    // The menu takes the focus, and arrow keys move it.
    expect(document.activeElement).toBe(items[0]);
    items[0]!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }));
    expect(document.activeElement).toBe(items[1]);
    // Escape closes it and gives the focus back.
    items[1]!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await view.settle();
    expect(view.element.querySelector('[role="menu"]')).toBeNull();
    expect(document.activeElement).toBe(button);
    view.fixture.destroy();
  });

  it('has no Editing for someone who can only suggest', async () => {
    const view = await render('viewing', false);
    const suggest = view.q<HTMLButtonElement>('mode-edit')!;
    expect(suggest.textContent.trim()).toBe('Suggest');
    suggest.click();
    expect(view.changed).toEqual(['suggesting']);
    view.q<HTMLButtonElement>('mode-switch')!.click();
    await view.settle();
    expect(view.q('mode-editing')).toBeNull();
    expect(view.element.querySelectorAll('[role="menuitemradio"]')).toHaveLength(2);
  });

  it('has an Edit button while viewing, for phones, which gives its focus to the switch', async () => {
    const view = await render('viewing');
    const edit = view.q<HTMLButtonElement>('mode-edit')!;
    edit.focus();
    edit.click();
    expect(view.changed).toEqual(['editing']);
    view.fixture.componentRef.setInput('mode', 'editing');
    await view.settle();
    expect(view.q('mode-edit')).toBeNull();
    expect(document.activeElement).toBe(view.q('mode-switch'));
    view.fixture.destroy();
  });

  it('says which mode was chosen, and nothing for the current one', async () => {
    const view = await render('editing');
    view.q<HTMLButtonElement>('mode-switch')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('mode-editing')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('mode-switch')!.click();
    await view.settle();
    view.q<HTMLButtonElement>('mode-viewing')!.click();
    await view.settle();
    expect(view.changed).toEqual(['viewing']);
    view.fixture.destroy();
  });

  it('waits while Suggesting starts', async () => {
    const view = await render();
    view.fixture.componentRef.setInput('busy', true);
    await view.settle();
    expect(view.q<HTMLButtonElement>('mode-switch')!.disabled).toBe(true);
    view.fixture.destroy();
  });
});
