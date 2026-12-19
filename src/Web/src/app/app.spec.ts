import { TestBed } from '@angular/core/testing';
import { App } from './app';

describe('App', () => {
  it('renders the application name and upload mount', async () => {
    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;

    expect(root.querySelector('h1')?.textContent).toBe('UPS Label Formatter');
    expect(root.querySelector('app-upload')).not.toBeNull();
  });
});
