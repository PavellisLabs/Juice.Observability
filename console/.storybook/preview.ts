import type { Preview } from '@storybook/angular';

const preview: Preview = {
  globalTypes: {
    mode: { description: 'Colour mode', toolbar: { title: 'Mode', icon: 'mirror', dynamicTitle: true, items: ['light', 'dark'] } },
  },
  initialGlobals: { mode: 'light' },
  parameters: { layout: 'padded', a11y: { test: 'error' } },
};
export default preview;
