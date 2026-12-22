import { parseSync, Visitor, type ESTree } from "vite";

const registrations = new Set(["test", "it", "describe", "suite"]);
const switches = new Set(["skip", "todo", "only", "runOnly"]);

function property(node: ESTree.Node) {
  if (node.type === "Identifier") return node.name;
  if (node.type === "Literal" && typeof node.value === "string") return node.value;
  return "";
}

function empty(body: ESTree.Node | null): boolean {
  if (!body || body.type === "Literal" || body.type === "EmptyStatement") return true;
  if (body.type === "BlockStatement") return body.body.every(empty);
  if (body.type === "ReturnStatement") return empty(body.argument);
  if (body.type === "UnaryExpression" && body.operator === "void") return empty(body.argument);
  return body.type === "Identifier" && body.name === "undefined";
}

function bindings(program: ESTree.Program) {
  const names = new Map<string, string>();
  const locals = new Map<string, ESTree.Node>();
  for (const node of program.body) {
    if (node.type === "FunctionDeclaration" && node.id) locals.set(node.id.name, node);
    if (node.type === "VariableDeclaration") {
      for (const { id, init } of node.declarations)
        if (id.type === "Identifier" && init) locals.set(id.name, init);
    }
    if (
      node.type !== "ImportDeclaration" ||
      node.source.value !== "node:test" ||
      node.importKind === "type"
    )
      continue;
    for (const spec of node.specifiers) {
      const name = spec.type === "ImportSpecifier" ? property(spec.imported) : "test";
      if (registrations.has(name)) names.set(spec.local.name, name);
    }
  }
  const resolve = (node: ESTree.Node) =>
    node.type === "Identifier" ? (locals.get(node.name) ?? node) : node;
  return { names, resolve };
}

// Use the build's TypeScript parser so comments, strings and fixture data aren't
// mistaken for test APIs. A parameterised test can run many times at one call site.
export function testDeclarations(file: string, text: string, entry: boolean) {
  const problems: string[] = [];
  const sites = new Set<string>();
  const { program, errors } = parseSync(file, text);
  if (errors.length)
    problems.push(`${file}: cannot check test declarations: ${errors[0]!.message}`);
  const { names, resolve } = bindings(program);
  if (!names.size || errors.length) return { problems, sites };

  const contexts = new Set<string>();
  function api(node: ESTree.Node): string | undefined {
    if (node.type === "Identifier") return names.get(node.name);
    if (node.type !== "MemberExpression") return;
    const owner = api(node.object);
    if ((owner && registrations.has(owner)) || contexts.has(property(node.object)))
      return property(node.property);
  }

  function location(offset: number) {
    const line = text.slice(0, offset).split("\n").length;
    return `${line}:${offset - text.lastIndexOf("\n", offset - 1)}`;
  }
  function report(node: ESTree.Node, message: string) {
    problems.push(`${file}:${location(node.start)}: ${message}`);
  }

  function checkBody(call: ESTree.CallExpression, body: ESTree.Node | undefined) {
    if (
      body?.type === "ArrowFunctionExpression" ||
      body?.type === "FunctionExpression" ||
      body?.type === "FunctionDeclaration"
    ) {
      const context = body.params[0];
      if (context?.type === "Identifier") contexts.add(context.name);
      if (empty(body.body))
        report(call, "Empty test or suite. Replace the placeholder with a real test body.");
    } else if (
      !body ||
      body.type === "TemplateLiteral" ||
      body.type === "ObjectExpression" ||
      empty(body)
    ) {
      report(call, "Missing test body. Implement the test instead of registering a placeholder.");
    }
  }

  new Visitor({
    MemberExpression(node) {
      const key = api(node);
      if (key && switches.has(key))
        report(
          node,
          `Remove .${key}. Run an individual file with node --test instead of disabling tests.`,
        );
    },
    CallExpression(node) {
      const kind = api(node.callee);
      if (!kind || !registrations.has(kind)) return;
      if (kind === "test" || kind === "it") {
        // Node reports t.test at the method name, not at the start of t.
        const target = node.callee;
        const offset =
          target.type !== "MemberExpression"
            ? target.start
            : target.computed
              ? target.end
              : target.property.start;
        sites.add(location(offset));
        if (!entry)
          report(
            node,
            "Undiscovered test. Register it in tests/<feature>/*.test.ts, *.browser.ts or *.integration.ts, not in a helper.",
          );
      }
      const args = node.arguments.map(resolve);
      checkBody(node, args.at(-1));
      for (const argument of args) {
        if (argument.type !== "ObjectExpression") continue;
        for (const option of argument.properties) {
          if (option.type !== "Property") continue;
          const key = property(option.key);
          if (switches.has(key)) report(option, `Remove the ${key} option. All tests must run.`);
        }
      }
    },
  }).visit(program);
  return { problems, sites };
}
