'use strict';
const { randomUUID } = require('node:crypto');
const path = require('node:path');

// A declaration file without a module symbol exposes no public surface at all.
class NoDeclarations extends Error {}

function envelope(cause) {
  return JSON.stringify({ compatible: false, error: 'SDK_SURFACE_UNAVAILABLE', cause, correlationId: randomUUID() });
}

function compare(ts, base, candidate) {
  const program = ts.createProgram([base, candidate], { strict: true, noEmit: true, skipLibCheck: false, target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.NodeNext, moduleResolution: ts.ModuleResolutionKind.NodeNext });
  if (ts.getPreEmitDiagnostics(program).some(d => d.category === ts.DiagnosticCategory.Error)) {
    return { exit: 1, output: envelope('unreadable-declarations') };
  }
  const checker = program.getTypeChecker();
  function exportsOf(path) {
    const source = program.getSourceFile(path);
    const module = source && checker.getSymbolAtLocation(source);
    if (!module) throw new NoDeclarations();
    return new Map(checker.getExportsOfModule(module).map(s => [s.name, s]));
  }
  function symbolType(symbol) {
    return (symbol.flags & ts.SymbolFlags.Type) ? checker.getDeclaredTypeOfSymbol(symbol) : checker.getTypeOfSymbolAtLocation(symbol, symbol.valueDeclaration || symbol.declarations[0]);
  }
  function members(type) { return new Map(checker.getPropertiesOfType(type).map(s => [s.name, s])); }
  function same(a, b) {
    return checker.isTypeAssignableTo(a, b) && checker.isTypeAssignableTo(b, a);
  }
  const differences = [];
  const typeFlags = ts.TypeFormatFlags.NoTruncation | ts.TypeFormatFlags.UseFullyQualifiedType;
  const declarationRoots = [path.dirname(path.resolve(base)), path.dirname(path.resolve(candidate))];
  function canonicalType(text) {
    return text.replace(/import\("([^"\\]+)"/g, (all, imported) => {
      const normal = imported.replaceAll('\\', '/');
      for (const marker of ['/node_modules/', '/sdks/']) {
        const at = normal.lastIndexOf(marker);
        if (at >= 0) return `import("<snapshot>${normal.slice(at)}"`;
      }
      for (const root of declarationRoots) {
        const prefix = root.replaceAll('\\', '/') + '/';
        if (normal.startsWith(prefix)) return `import("<declaration>/${normal.slice(prefix.length)}"`;
      }
      if (path.isAbsolute(imported)) throw new Error('unbound import path');
      return all;
    });
  }
  function describe(symbol) {
    return { type: canonicalType(checker.typeToString(symbolType(symbol), undefined, typeFlags)),
             optional: !!(symbol.flags & ts.SymbolFlags.Optional) };
  }
  function record(kind, segments, previous, next) {
    const item = { kind, path: segments.join('.'), segments };
    if (previous) item.before = describe(previous);
    if (next) item.after = describe(next);
    differences.push(item);
  }
  function absentOperation(symbol) {
    return !!(symbol.flags & ts.SymbolFlags.Optional) &&
      !!(checker.getNonNullableType(symbolType(symbol)).flags & ts.TypeFlags.Never);
  }
  function compareMembers(oldType, newType, level, paths, prefix) {
    const oldMembers = members(oldType), newMembers = members(newType);
    for (const [name, previous] of oldMembers) {
      const next = newMembers.get(name), segments = [...prefix, name];
      if (paths && level === 0 && absentOperation(previous)) {
        if (next && !absentOperation(next)) record('added', segments, null, next);
        continue;
      }
      if (!next) { record('removed', segments, previous, null); continue; }
      const oldMember = symbolType(previous), newMember = symbolType(next);
      if (level > 0) {
        if (!!(previous.flags & ts.SymbolFlags.Optional) !== !!(next.flags & ts.SymbolFlags.Optional)) {
          record('changed', segments, previous, next);
        }
        compareMembers(oldMember, newMember, level - 1, paths, segments);
      } else if (!same(oldMember, newMember) || !!(previous.flags & ts.SymbolFlags.Optional) !== !!(next.flags & ts.SymbolFlags.Optional)) {
        record('changed', segments, previous, next);
      }
    }
    for (const [name, next] of newMembers) {
      if (!oldMembers.has(name) && !(paths && level === 0 && absentOperation(next))) record('added', [...prefix, name], null, next);
    }
  }
  const oldExports = exportsOf(base), newExports = exportsOf(candidate);
  for (const [name, previous] of oldExports) {
    const next = newExports.get(name);
    if (!next) { record('removed', [name], previous, null); continue; }
    const oldType = symbolType(previous), newType = symbolType(next);
    const depth = name === 'components' || name === 'paths' ? 2 : name === 'operations' ? 1 : 0;
    if (depth) compareMembers(oldType, newType, depth - 1, name === 'paths', [name]);
    else if (!same(oldType, newType)) record('changed', [name], previous, next);
  }
  for (const [name, next] of newExports) {
    if (!oldExports.has(name)) record('added', [name], null, next);
  }
  differences.sort((a, b) => {
    const left = JSON.stringify([a.segments, a.kind]), right = JSON.stringify([b.segments, b.kind]);
    return left < right ? -1 : left > right ? 1 : 0;
  });
  return { exit: 0, output: JSON.stringify({ compatible: differences.every(d => d.kind === 'added'), differences }) };
}

try {
  // The compiler is loaded inside the guarded region: a checkout without a
  // resolvable typescript module is a closed error path with a reason token
  // and a correlation identifier, never a raw Node stack trace.
  const ts = require('typescript');
  const result = compare(ts, process.argv[2], process.argv[3]);
  process.stdout.write(result.output);
  process.exitCode = result.exit;
} catch (error) {
  const cause = error && error.code === 'MODULE_NOT_FOUND'
    ? 'typescript-unavailable'
    : error instanceof NoDeclarations ? 'no-declarations' : 'comparison-failed';
  process.stdout.write(envelope(cause));
  process.exitCode = 1;
}
