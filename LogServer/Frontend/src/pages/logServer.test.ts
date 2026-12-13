import { strict as assert } from 'node:assert';
import { describe, it } from 'node:test';

import { asked, field, open, submit, until } from '../../test/logServer.ts';
import type { LogServerSettings, LogServerStatus } from '../api/client.ts';

const { logServerPage } = await import('./logServer.ts');

function sampleStatus(): LogServerStatus {
    return {
        directory:             '/var/lib/logservercli/uploads',
        http: {
            listening:           true,
            url:                 'https://logs.example.org:8363/',
            publicURL:           'https://logs.example.org:8363/',
            listen:              'https://any:8363/',
            tls:                 true,
            clientCertificates:  'require',
            certificate: {
                certificate:  'store',
                fullchain:    null,
                privateKey:   null,
                label:        'upload-cert',
                shows:        'CN=logs.example.org',
                thumbprint:   'AA',
                notAfter:     '2027-06-01T00:00:00Z',
                problem:      null
            },
            timeout:             3600,
            anonymous:           false,
            refused:             2
        },
        sftp: {
            serving:    true,
            port:       22363,
            path:       '/upload',
            passwords:  false,
            refused:    1
        },
        maxFileSize:           104_857_600,
        maxTotalSize:          1_073_741_824,
        maxUploadsPerStation:  50,
        retentionDays:         30,
        evictOldest:           true,
        freeSpace:             10_737_418_240,
        uploads:               12,
        totalSize:             52_428_800,
        evicted:               3,
        expired:               1,
        uploaders:             4,
        chargingStations:      4,
        latest:                null
    };
}

function sampleSettings(): LogServerSettings {
    return {
        directory:             'uploads',
        http:                  true,
        httpListen:            'any',
        httpPort:              8363,
        tls:                   { certificate: 'store' },
        clientCertificates:    'require',
        publicURL:             'https://logs.example.org:8363/',
        httpUploadTimeout:     3600,
        anonymousHTTP:         false,
        sftp:                  true,
        maxFileSize:           104_857_600,
        maxTotalSize:          1_073_741_824,
        maxUploads:            null,
        maxStationSize:        null,
        maxUploadsPerStation:  50,
        retentionDays:         30,
        minFreeSpace:          null,
        maxUploadsPerMinute:   null,
        evictOldest:           true
    };
}

describe('logServerPage', () => {

    it('draws kept statistics, mTLS status, active quotas, HTTP upload URL and SFTP instructions', async () => {

        const root = await open(
            logServerPage,
            '/logServer',
            [ 'uploads:read' ],
            req => {
                if (req.method === 'GET' && req.path === '/logServer')
                    return sampleStatus();
                if (req.method === 'GET' && req.path === '/logServer/settings')
                    return sampleSettings();
                return undefined;
            },
            el => el.querySelector('#kept') !== null
        );

        const keptText = root.querySelector('#kept')?.textContent ?? '';
        const httpText = root.querySelector('#http-uploads')?.textContent ?? '';
        const sftpText = root.querySelector('#sftp-uploads')?.textContent ?? '';

        assert.match(keptText, /at most 1\.0 GiB in all/);
        assert.match(keptText, /kept for 30 day\(s\)/);
        assert.match(keptText, /evicts oldest/);
        assert.match(keptText, /3 evicted, 1 expired/);
        assert.match(httpText, /CN=logs\.example\.org/);
        assert.match(httpText, /mTLS required/);
        assert.match(httpText, /clientRoot/);
        assert.match(sftpText, /22363/);
        assert.ok(root.querySelector('.notice'), 'read-only notice shown without configuration:edit');
        assert.equal(root.querySelector<HTMLButtonElement>('#logserver-settings button[type="submit"]')?.disabled, true);

    });

    it('saves runtime settings over PUT /logServer/settings and clears emptied optional quotas to null', async () => {

        let settings = sampleSettings();
        let status   = sampleStatus();

        const root = await open(
            logServerPage,
            '/logServer',
            [ 'uploads:read', 'configuration:edit' ],
            req => {
                if (req.method === 'GET' && req.path === '/logServer')
                    return status;
                if (req.method === 'GET' && req.path === '/logServer/settings')
                    return settings;
                if (req.method === 'PUT' && req.path === '/logServer/settings') {
                    const patch = req.body as Partial<LogServerSettings>;
                    settings = { ...settings, ...patch };
                    status   = {
                        ...status,
                        maxTotalSize:  settings.maxTotalSize,
                        retentionDays: settings.retentionDays
                    };
                    return {
                        said:                  'Saved, and in effect.',
                        settings,
                        configured:            settings,
                        status,
                        waitingForRestart:     [],
                        overriddenBySwitches:  []
                    };
                }
                return undefined;
            },
            el => el.querySelector('#logserver-settings') !== null
        );

        field(root, '#logserver-settings', 'maxTotalSize').value  = '';
        field(root, '#logserver-settings', 'retentionDays').value = '14';
        submit(root, '#logserver-settings');

        await until(() => root.querySelector('#logserver-settings-note')?.textContent === 'Saved, and in effect.',
                    'runtime settings save note did not show');

        const putCall = asked.find(a => a.method === 'PUT' && a.path === '/logServer/settings');
        assert.ok(putCall);
        assert.equal((putCall.body as Record<string, unknown>).maxTotalSize, null);
        assert.equal((putCall.body as Record<string, unknown>).retentionDays, 14);

    });

});
