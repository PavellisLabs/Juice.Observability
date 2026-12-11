import { defineConfig } from 'vitest/config';

// Half the cores, not Vitest's cores−1: on a loaded machine (other suites, a build) the default oversubscribes it, and chart specs that
// take ~0.5 s alone ran past the 5 s limit (#432). CI's 4-core runners get 2 workers.
export default defineConfig({ test: { maxWorkers: '50%' } });
