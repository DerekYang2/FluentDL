// @ts-check
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';
import lucode from 'lucode-starlight';
import starlightImageZoom from 'starlight-image-zoom';
import starlightLinksValidator from 'starlight-links-validator';

// https://astro.build/config
export default defineConfig({
	site: 'https://derekyang2.github.io',
	base: '/FluentDL',
	integrations: [
		starlight({
			title: 'FluentDL',
			description: 'Documentation for FluentDL, a suite of audio tools for Windows and a cross-platform CLI.',
			logo: { src: './src/assets/logo.png' },
			favicon: '/favicon.png',
			customCss: ['./src/styles/custom.css'],
			social: [{ icon: 'github', label: 'GitHub', href: 'https://github.com/DerekYang2/FluentDL' }],
			editLink: { baseUrl: 'https://github.com/DerekYang2/FluentDL/edit/master/docs/' },
			lastUpdated: true,
			components: {
				MarkdownContent: './src/components/MarkdownContent.astro',
			},
			plugins: [lucode(), starlightImageZoom(), starlightLinksValidator()],
			sidebar: [
				{ label: 'Getting started', items: ['installation', 'first-steps'] },
				{
					label: 'Services',
					items: [
						'services',
						'services/deezer',
						'services/qobuz',
						'services/spotify',
						'services/tidal',
						'services/youtube',
					],
				},
				{ label: 'Using FluentDL', items: ['search', 'local-explorer', 'queue', 'settings'] },
				{
					label: 'CLI',
					items: [
						'cli',
						'cli/configuration',
						'cli/commands',
						'cli/scripting-and-agents',
					],
				},
				{ label: 'Guides', items: ['download-folders', 'replaygain', 'ai-fallback-matching'] },
				{ label: 'Help', items: ['troubleshooting', 'logging-and-diagnostics'] },
				{ label: 'Development', items: ['development', 'packaging'] },
			],
		}),
	],
});
