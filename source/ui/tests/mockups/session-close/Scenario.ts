import type { Turn } from "../session-fold/Scenario.ts";

export type Session = {
  readonly id: string;
  readonly title: string;
  readonly turns: readonly Turn[];
};

const turn = (id: string, prompt: string, answer: string, duration: string): Turn => ({
  id,
  prompt,
  answer,
  duration,
  startedAt: "2026-12-07T09:00:00Z",
  work: [],
});

export const sessions: readonly Session[] = [
  {
    id: "close-preview-1",
    title: "Fix flaky upload test",
    turns: [
      turn(
        "upload-cause",
        "The upload test fails about one run in ten. Find out why and fix it.",
        "The test raced the progress event against the completion callback. It now waits for the upload promise instead of the last progress tick. I ran it 200 times without a failure.",
        "3m 12s",
      ),
    ],
  },
  {
    id: "close-preview-2",
    title: "Release notes for 4.2",
    turns: [
      turn(
        "notes-draft",
        "Draft release notes for 4.2 from the merged pull requests.",
        "Drafted notes under three headings: new, improved and fixed. Two internal refactors are left out because they don’t change behavior. The draft is in docs/releases/4.2.md.",
        "1m 04s",
      ),
      turn(
        "notes-tone",
        "Make it a little less formal.",
        "Done. Shorter sentences, second person, and the upgrade step is now the first bullet.",
        "18s",
      ),
    ],
  },
  {
    id: "close-preview-3",
    title: "Rename billing tables",
    turns: [
      turn(
        "billing-plan",
        "Plan a migration that renames the billing tables without downtime.",
        "Add views under the new names first, move readers to the views, then swap the tables and the views in one transaction. Writers move last. Each step can be rolled back on its own.",
        "2m 40s",
      ),
    ],
  },
  {
    id: "close-preview-4",
    title: "Dark mode contrast",
    turns: [
      turn(
        "contrast-audit",
        "Audit dark mode text contrast.",
        "Four labels fall below 4.5:1, all secondary text on raised surfaces. Lightening the secondary text token by one step fixes all four without changing the primary text.",
        "52s",
      ),
    ],
  },
  {
    id: "close-preview-5",
    title: "Why is CI slow?",
    turns: [
      turn(
        "ci-profile",
        "CI went from 6 to 14 minutes this week. What changed?",
        "The dependency cache key now includes the lockfile hash and a timestamp, so it never hits. Removing the timestamp restores the cache; the first run after that warms it again.",
        "4m 55s",
      ),
    ],
  },
  {
    id: "close-preview-6",
    title: "Onboarding copy",
    turns: [
      turn(
        "onboarding-copy",
        "Tighten the onboarding copy on the first three screens.",
        "Cut each screen to one sentence and one action. The second screen’s permission request now explains why before it asks.",
        "41s",
      ),
    ],
  },
];
