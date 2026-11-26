import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';

const modulePath = new URL('../../BOTGC.EventPlaybook.Web/wwwroot/poster-session-state.js', import.meta.url);
const source = await readFile(modulePath, 'utf8');
const stateModule = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);

const {
    chooseNewestStoredSession,
    conceptsForGeneration,
    getSessionContentTimestamp,
    mergeSupportingImages,
    selectPreferredConcept
} = stateModule;

function storedSession(generationId, generatedAt, overrides = {}) {
    return {
        savedAt: generatedAt,
        generationSnapshot: { id: generationId, generatedAt },
        concepts: [],
        artworkByOutput: {},
        ...overrides
    };
}

test('a mount-time save cannot make an old concept generation newer', () => {
    const oldBrowser = storedSession('batch-1', '2026-09-09T09:00:00.000Z', {
        savedAt: '2026-09-09T12:00:00.000Z',
        contentUpdatedAt: '2026-09-09T12:00:00.000Z'
    });
    const latestServer = storedSession('batch-2', '2026-09-09T10:00:00.000Z', {
        savedAt: '2026-09-09T10:01:00.000Z',
        contentUpdatedAt: '2026-09-09T10:01:00.000Z'
    });

    assert.equal(chooseNewestStoredSession(latestServer, oldBrowser), latestServer);
});

test('the more complete copy wins within the same generation', () => {
    const server = storedSession('batch-2', '2026-09-09T10:00:00.000Z', {
        concepts: [{ id: 'concept-1', generationId: 'batch-2', artworkSource: null }]
    });
    const browser = storedSession('batch-2', '2026-09-09T10:00:00.000Z', {
        concepts: [{ id: 'concept-1', generationId: 'batch-2', artworkSource: 'data:image/png;base64,new' }]
    });

    assert.equal(chooseNewestStoredSession(server, browser), browser);
});

test('restoration rejects concepts belonging to a different batch', () => {
    const concepts = [
        { id: 'concept-1', generationId: 'batch-1' },
        { id: 'concept-2', generationId: 'batch-2' },
        { id: 'concept-3', generationId: 'batch-1' }
    ];

    assert.deepEqual(conceptsForGeneration(concepts, 'batch-2'), [concepts[1]]);
});

test('a stale catalogue generation cannot override a newer server generation', () => {
    const server = storedSession('batch-1', '2026-09-09T11:00:00.000Z');
    const browser = storedSession('batch-2', '2026-09-09T10:00:00.000Z');

    assert.equal(chooseNewestStoredSession(server, browser), server);
});

test('the selected concept wins, otherwise the first ready concept is the default', () => {
    const concepts = [
        { id: 'concept-2', index: 1, generationId: 'batch-2', artworkSource: '/two' },
        { id: 'concept-1', index: 0, generationId: 'batch-2', artworkSource: '/one' },
        { id: 'concept-3', index: 2, generationId: 'batch-1', artworkSource: '/old' }
    ];

    assert.equal(selectPreferredConcept(concepts, 'concept-2', 'batch-2').id, 'concept-2');
    assert.equal(selectPreferredConcept(concepts, '', 'batch-2').id, 'concept-1');
});

test('event-specific supporting images survive a newer campaign generation', () => {
    const current = [{ id: 'new', fileName: 'menu.png', dataUrl: '/menu' }];
    const older = [
        { id: 'captain', fileName: 'captain.jpg', dataUrl: 'data:image/jpeg;base64,captain' },
        { id: 'new', fileName: 'duplicate.png', dataUrl: '/duplicate' }
    ];

    assert.deepEqual(mergeSupportingImages(current, older), [current[0], older[0]]);
});

test('legacy records use generation time instead of a later storage timestamp', () => {
    const legacy = storedSession('batch-1', '2026-09-09T09:00:00.000Z', {
        savedAt: '2026-09-09T12:00:00.000Z'
    });

    assert.equal(getSessionContentTimestamp(legacy), Date.parse('2026-09-09T09:00:00.000Z'));
});
