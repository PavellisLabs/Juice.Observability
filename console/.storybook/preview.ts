import type { Preview } from '@storybook/angular';

const preview: Preview = {
  globalTypes: {
    mode: { description: 'Colour mode', toolbar: { title: 'Mode', icon: 'mirror', dynamicTitle: true, items: ['light', 'dark'] } },
  },
  initialGlobals: { mode: 'light' },
  // The stories pass the mode to ThemeService, as the Console's theme switch does.
  decorators: [(story, context) => {
    const rendered = story();
    return { ...rendered, props: { ...rendered.props, mode: context.globals['mode'] } };
  }],
  parameters: { layout: 'padded', a11y: { test: 'error' } },
};
export default preview;
