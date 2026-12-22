import test from "node:test";
import { checkSessionMapping, type MappingCase } from "./SessionClientMapping.ts";
import {
  sessionId,
  executionId,
  boundaryId,
  cursor,
  content,
  prepassDetails,
} from "./SessionClientFixtures.ts";

const mappings: MappingCase[] = [
  {
    name: "content flattens every cursor member",
    call: (client) => client.getMessageContent(sessionId, cursor),
    method: "GET",
    path: `/api/sessions/${sessionId}/content`,
    query: {
      executionId,
      messageId: cursor.message.messageId,
      role: "assistant",
      historyRevision: "7",
      segmentIndex: "3",
      utf8Offset: "11",
    },
    response: content,
  },
  {
    name: "prepass details page by revision and offsets",
    call: (client) =>
      client.getPrepassDetails(sessionId, {
        boundaryId,
        category: "skills",
        historyRevision: 7,
        candidateOffset: 3,
        resultOffset: 1,
      }),
    method: "GET",
    path: `/api/sessions/${sessionId}/prepass/${boundaryId}/skills`,
    query: { historyRevision: "7", candidateOffset: "3", resultOffset: "1" },
    response: prepassDetails,
  },
];

for (const mapping of mappings)
  void test(mapping.name, { timeout: 5_000 }, (t) => checkSessionMapping(t, mapping));
