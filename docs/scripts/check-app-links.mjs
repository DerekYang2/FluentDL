// Checks links to this site from outside it, in the app's source and the repository's Markdown files.
// Each link has to point at a page in the last build, and at a heading on that page if it has a #anchor.
// Run it after `npm run build`.
import { existsSync } from 'node:fs';
import { readdir, readFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const docsDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repoRoot = path.dirname(docsDir);
const distDir = path.join(docsDir, 'dist');

const linkPattern = /https:\/\/derekyang2\.github\.io\/FluentDL\/?([^\s"'<>)#]*)(?:#([^\s"'<>)]*))?/gi;
const extensions = new Set(['.cs', '.xaml', '.md', '.resw', '.ps1', '.yml']);
const skippedFolders = new Set(['.git', '.vs', 'artifacts', 'bin', 'docs', 'node_modules', 'obj']);

async function* sourceFiles(folder) {
	for (const entry of await readdir(folder, { withFileTypes: true })) {
		const fullPath = path.join(folder, entry.name);
		if (entry.isDirectory()) {
			if (!skippedFolders.has(entry.name)) yield* sourceFiles(fullPath);
		} else if (extensions.has(path.extname(entry.name))) {
			yield fullPath;
		}
	}
}

if (!existsSync(distDir)) {
	console.error('No build found. Run `npm run build` first.');
	process.exit(1);
}

const problems = [];
let checked = 0;

for await (const file of sourceFiles(repoRoot)) {
	const text = await readFile(file, 'utf8');
	for (const match of text.matchAll(linkPattern)) {
		checked++;
		// Drop punctuation that ends a sentence, as in "See https://.../packaging/."
		const pagePath = match[1].replace(/[.,;:]+$/, '');
		const anchor = match[2]?.replace(/[.,;:]+$/, '');
		const where = `${path.relative(repoRoot, file)}:${text.slice(0, match.index).split('\n').length}`;

		const pageFile = path.join(distDir, pagePath, 'index.html');
		if (!existsSync(pageFile)) {
			problems.push(`${where}: no page for ${match[0]}`);
		} else if (anchor && !(await readFile(pageFile, 'utf8')).includes(`id="${anchor}"`)) {
			problems.push(`${where}: no heading #${anchor} for ${match[0]}`);
		}
	}
}

if (problems.length > 0) {
	console.error(`${problems.length} of ${checked} links to the docs site are broken:\n${problems.join('\n')}`);
	process.exit(1);
}
console.log(`All ${checked} links to the docs site work.`);
