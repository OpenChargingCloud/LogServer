import { strict as assert } from 'node:assert';
import { describe, it } from 'node:test';

import { asked, open, settled, until } from '../../test/logServer.ts';

const { uploadsPage } = await import('./uploads.ts');

const sampleUploads = [
    {
        id:               2,
        timestamp:        '2026-12-13T01:10:00.000Z',
        protocol:         'HTTP',
        uploader:         'CS001',
        chargingStation:  'CS001',
        fileName:         'diagnostics.zip',
        storedAs:         'CS001/20261213T011000000Z-2-diagnostics.zip',
        size:             4096,
        sha256:           'abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789',
        remoteAddress:    '192.0.2.10:50000',
        contentType:      'application/zip',
        userAgent:        'Charger/1.0'
    },
    {
        id:               1,
        timestamp:        '2026-12-13T01:05:00.000Z',
        protocol:         'SFTP',
        uploader:         'CS002',
        chargingStation:  'CS002',
        fileName:         'boot.log',
        storedAs:         'CS002/20261213T010500000Z-1-boot.log',
        size:             128,
        sha256:           '1111111111111111111111111111111111111111111111111111111111111111',
        remoteAddress:    '192.0.2.11:51000'
    }
];

describe('uploadsPage', () => {

    it('lists uploads, inspects a zip archive, previews its log entry, switches head/tail and filters lines', async () => {

        const root = await open(
            uploadsPage,
            '/logServer/uploads',
            [ 'uploads:read', 'uploads:edit' ],
            req => {
                if (req.method === 'GET' && req.path === '/logServer/uploads')
                    return {
                        total:             sampleUploads.length,
                        uploads:           sampleUploads,
                        uploaders:         [ 'CS001', 'CS002' ],
                        chargingStations:  [ 'CS001', 'CS002' ]
                    };

                if (req.method === 'GET' && req.path === '/logServer/uploads/2/inspect')
                    return {
                        id:                2,
                        fileName:          'diagnostics.zip',
                        size:              4096,
                        kind:              'zip',
                        entriesTruncated:  false,
                        entries: [
                            { path: 'var/log/ocpp.log', size: 600_000 },
                            { path: 'etc/config.json',  size: 240 }
                        ]
                    };

                if (req.method === 'GET' && req.path === '/logServer/uploads/2/preview') {
                    const mode   = req.query.get('mode') ?? 'head';
                    const entry  = req.query.get('entry') ?? '';
                    return {
                        id:          2,
                        name:        entry,
                        binary:      false,
                        totalSize:   600_000,
                        shownBytes:  262_144,
                        truncated:   true,
                        mode,
                        text:        mode === 'tail'
                                         ? 'INFO boot ok\nERROR connector faulted\nINFO retry'
                                         : 'INFO header line 1\nINFO header line 2'
                    };
                }

                return undefined;
            },
            el => el.querySelectorAll('tr.upload').length === 2
        );

        assert.equal(root.querySelector('#uploads-total')?.textContent, '2');
        assert.ok(root.querySelector('[data-remove="2"]'), 'remove button shown with uploads:edit');

        // Inspect upload 2 (diagnostics.zip) -> auto-selects var/log/ocpp.log in tail mode.
        root.querySelector<HTMLButtonElement>('[data-inspect="2"]')?.click();

        await until(() => root.querySelector('[data-log-text="2"]') !== null,
                    'archive log preview did not render');

        assert.equal(root.querySelectorAll('table.archive-entries tbody tr').length, 2);
        assert.match(root.querySelector('[data-log-text="2"]')!.textContent ?? '', /ERROR connector faulted/);

        // Live line filter inside the log viewer.
        const filterInput = root.querySelector<HTMLInputElement>('[data-line-filter="2"]')!;
        filterInput.value = 'error';
        filterInput.dispatchEvent(new Event('input', { bubbles: true }));
        await settled();

        assert.equal(root.querySelector('[data-log-text="2"]')!.textContent, 'ERROR connector faulted');
        assert.match(root.querySelector('[data-line-matches="2"]')!.textContent ?? '', /1 of 3/);

        // Switch from End (tail) to Beginning (head).
        filterInput.value = '';
        filterInput.dispatchEvent(new Event('input', { bubbles: true }));
        root.querySelector<HTMLButtonElement>('[data-mode="head"]')?.click();

        await until(() => (root.querySelector('[data-log-text="2"]')?.textContent ?? '').includes('header line 1'),
                    'head mode preview did not render');

        assert.ok(asked.some(a => a.path === '/logServer/uploads/2/preview' && a.query.get('mode') === 'head'));

    });

    it('hides remove actions for read-only viewers and filters by charging station', async () => {

        const root = await open(
            uploadsPage,
            '/logServer/uploads',
            [ 'uploads:read' ],
            req => {
                if (req.method === 'GET' && req.path === '/logServer/uploads') {
                    const station  = req.query.get('chargingStation');
                    const matched  = station ? sampleUploads.filter(u => u.chargingStation === station) : sampleUploads;
                    return {
                        total:             matched.length,
                        uploads:           matched,
                        uploaders:         [ 'CS001', 'CS002' ],
                        chargingStations:  [ 'CS001', 'CS002' ]
                    };
                }
                return undefined;
            },
            el => el.querySelectorAll('tr.upload').length === 2
        );

        assert.equal(root.querySelector('[data-remove="2"]'), null);

        const select = root.querySelector<HTMLSelectElement>('#filter-station')!;
        select.value = 'CS002';
        select.dispatchEvent(new Event('change', { bubbles: true }));

        await until(() => root.querySelectorAll('tr.upload').length === 1, 'station filter did not update table');
        assert.equal(root.querySelector('.upload-file')?.textContent, 'boot.log');

    });

    it('searches uploads and performs bulk selection, zip archive link and bulk removal', async () => {

        let list = [ ...sampleUploads ];

        const root = await open(
            uploadsPage,
            '/logServer/uploads',
            [ 'uploads:read', 'uploads:edit' ],
            req => {
                if (req.method === 'GET' && req.path === '/logServer/uploads') {
                    const search = req.query.get('search')?.toLowerCase();
                    const matched = search
                                        ? list.filter(u => u.fileName.toLowerCase().includes(search) || u.sha256.includes(search))
                                        : list;
                    return {
                        total:             matched.length,
                        uploads:           matched,
                        uploaders:         [ 'CS001', 'CS002' ],
                        chargingStations:  [ 'CS001', 'CS002' ]
                    };
                }

                if (req.method === 'POST' && req.path === '/logServer/uploads/remove') {
                    const body = req.body as { ids: number[] };
                    list = list.filter(u => !body.ids.includes(u.id));
                    return {
                        removed:     body.ids.length,
                        freedBytes:  4224,
                        ids:         body.ids,
                        said:        `${body.ids.length} upload(s) were removed.`
                    };
                }

                return undefined;
            },
            el => el.querySelectorAll('tr.upload').length === 2
        );

        // Search filter via #filter-search change event.
        const searchInput = root.querySelector<HTMLInputElement>('#filter-search')!;
        searchInput.value = 'boot.log';
        searchInput.dispatchEvent(new Event('change', { bubbles: true }));

        await until(() => root.querySelectorAll('tr.upload').length === 1, 'search filter did not narrow uploads');
        assert.ok(asked.some(a => a.path === '/logServer/uploads' && a.query.get('search') === 'boot.log'));

        // Clear search filter via #filter-clear.
        root.querySelector<HTMLButtonElement>('#filter-clear')?.click();
        await until(() => root.querySelectorAll('tr.upload').length === 2, 'filter-clear did not restore uploads');

        // Select all uploads and check bulk toolbar (.zip link + bulk remove).
        const selectAll = root.querySelector<HTMLInputElement>('#select-all-uploads')!;
        selectAll.checked = true;
        selectAll.dispatchEvent(new Event('change', { bubbles: true }));
        await settled();

        assert.equal(root.querySelector('#bulk-count')?.textContent, '2');
        const downloadHref = root.querySelector<HTMLAnchorElement>('#bulk-download')?.getAttribute('href') ?? '';
        assert.match(downloadHref, /\/logServer\/uploads\/archive\?ids=1%2C2|ids=1,2/);

        root.querySelector<HTMLButtonElement>('#bulk-remove')?.click();

        await until(() => root.querySelector('#no-uploads') !== null, 'bulk remove did not empty the table');
        assert.ok(asked.some(a => a.method === 'POST' && a.path === '/logServer/uploads/remove'));

    });

});
