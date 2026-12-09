import { nextTick } from 'vue';

export async function scrollModalStep(modal: HTMLElement, steps: HTMLElement, scrollTop: number): Promise<void> {
  const fromTop = steps.getBoundingClientRect().top;
  await nextTick();
  modal.scrollTop = scrollTop;
  // The shared viewport can scroll and move when the incoming step changes the dialog height.
  const offset = fromTop - steps.getBoundingClientRect().top;
  const leaving = steps.querySelectorAll<HTMLElement>(
    ':scope > .step-forward-leave-active, :scope > .step-back-leave-active');
  for (const pane of leaving) pane.style.top = `${offset}px`;
}
