# FluentDL docs

The source for https://derekyang2.github.io/FluentDL/, built with [Starlight](https://starlight.astro.build/) and the [Lucode](https://github.com/lucas-labs/lucode-starlight-theme) theme.

Each page is a Markdown file in `src/content/docs`. The sidebar order is in `astro.config.mjs`. A page's "Edit page" link opens its file in GitHub's editor.

## Preview the site

You need Node.js 22.12 or later. From this folder, run:

```
npm install
npm run dev
```

The site runs at http://localhost:4321/FluentDL/ and reloads when you save a file.

## Links

Start links to other pages with `/FluentDL/`, as in `/FluentDL/services/deezer/#get-your-arl`. The build fails if a link points at a page or heading that doesn't exist.

The app and the repository's README link to pages and headings on this site. `npm run check-app-links` checks those links against the last build. If you rename a page or a heading, update the links that use it.

## Publishing

The Docs workflow in `.github/workflows/docs.yml` builds the site for every pull request that changes this folder. When the change reaches `master`, the workflow publishes the site to GitHub Pages.
