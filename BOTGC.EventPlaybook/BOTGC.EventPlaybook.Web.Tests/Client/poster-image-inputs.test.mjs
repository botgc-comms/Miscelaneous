import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';

const source = await readFile(
    new URL('../../BOTGC.EventPlaybook.Web/wwwroot/poster-app.js', import.meta.url),
    'utf8'
);

function buildRequester(fetch, FileReader) {
    const imageHelpers = source.slice(
        source.indexOf('function isInlineArtworkSource'),
        source.indexOf('function serialiseSession')
    );
    const request = source.slice(
        source.indexOf('async function postPosterRequest'),
        source.indexOf('async function readApiResponse')
    );
    return new Function('fetch', 'FileReader', 'readApiResponse', `
        const POSTER_REQUEST_TIMEOUT_MS = 1000;
        ${imageHelpers}
        ${request}
        return postPosterRequest;
    `)(fetch, FileReader, response => response.json());
}

const savedImage = '/api/poster/artwork?key=event-1&outputId=supporting-1&version=1';
const imageData = 'data:image/png;base64,aW1hZ2U=';

function readFunction(name) {
    const match = new RegExp(`(?:async )?function ${name}\\(`).exec(source);
    assert.ok(match, name);
    return source.slice(match.index).split('\n}')[0] + '\n}';
}

test('explicit instructions to keep a face default to preserving the approved concept', () => {
    const preserve = new Function(`${readFunction('shouldPreserveSelectedConcept')}; return shouldPreserveSelectedConcept;`)();
    const session = { preserveSelectedConcept: null, form: { additionalInstructions: "You must not change the captain's face." } };
    assert.equal(preserve(session), true);
    assert.equal(preserve({ ...session, preserveSelectedConcept: false }), false);
    assert.equal(preserve({ ...session, form: { additionalInstructions: 'Use a brighter palette.' } }), false);
});

test('a square export fits the entire portrait concept at its existing aspect ratio', async () => {
    const drawCalls = [];
    const context = { fillRect() {}, drawImage: (...args) => drawCalls.push(args) };
    const canvas = { getContext: () => context, toDataURL: () => imageData };
    const image = { naturalWidth: 720, naturalHeight: 1280 };
    const size = new Function('document', 'loadImage', `
        ${readFunction('sizeApprovedConcept')}; return sizeApprovedConcept;
    `)({ createElement: () => canvas }, async () => image);
    await size({ width: 1080, height: 1080 }, imageData);
    assert.deepEqual(drawCalls, [[image, 236.25, 0, 607.5, 1080]]);
});

test('generation sends saved supporting images as image data and leaves the saved reference intact', async () => {
    const requests = [];
    class TestFileReader {
        readAsDataURL() {
            this.result = imageData;
            this.onload();
        }
    }
    const request = buildRequester(async (url, options) => {
        requests.push({ url, options });
        return url === savedImage
            ? new Response('image', { headers: { 'Content-Type': 'image/png' } })
            : Response.json({ dataUrl: imageData });
    }, TestFileReader);
    const supportingImages = [
        { fileName: 'captain.png', dataUrl: savedImage, source: 'uploaded' },
        { fileName: 'library.png', dataUrl: imageData, source: 'library' }
    ];

    for (const stage of ['concept', 'primary', 'variant']) {
        const url = `/api/poster/generate-${stage}`;
        assert.deepEqual(await request(url, { supportingImages }), { dataUrl: imageData });
        const [load, post] = requests.splice(0);
        assert.equal(load.url, savedImage);
        assert.equal(load.options.signal, post.options.signal);
        assert.equal(post.url, url);
        assert.deepEqual(JSON.parse(post.options.body).supportingImages, [
            { ...supportingImages[0], dataUrl: imageData },
            supportingImages[1]
        ]);
        assert.equal(supportingImages[0].dataUrl, savedImage);
    }
});

test('a missing saved supporting image is identified before a generation request is sent', async () => {
    const request = buildRequester(async url => {
        assert.equal(url, savedImage);
        return new Response(null, { status: 404 });
    }, undefined);

    await assert.rejects(
        request('/api/poster/generate-concept', { supportingImages: [{ fileName: 'captain.png', dataUrl: savedImage }] }),
        /Could not load the supporting image “captain.png”/
    );
});
