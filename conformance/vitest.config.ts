import { defineConfig } from "vitest/config";

// One implementation instance per test file (src/context.ts); files run in parallel as separate processes.
// Against an external instance (AM_BASE_URL) the files share it, so they run one at a time.
const external = !!process.env.AM_BASE_URL;

export default defineConfig({
  test: {
    include: ["tests/**/*.test.ts"],
    globalSetup: ["src/global-setup.ts"],
    pool: "forks",
    fileParallelism: !external,
    maxWorkers: external ? 1 : 4,
    testTimeout: 30000,
    hookTimeout: 60000,
    sequence: { concurrent: false },
    reporters: process.env.CI ? ["default"] : ["default"],
  },
});
