import type { StorybookConfig } from '@storybook/angular';

/** The Console's stories: the Observability components on synthetic fixtures (no API, no sign-in). */
const config: StorybookConfig = {
  stories: ['../src/stories/**/*.stories.ts'],
  addons: ['@storybook/addon-a11y', '@storybook/addon-docs'],
  framework: { name: '@storybook/angular', options: {} },
};
export default config;
