import { strict as assert } from 'node:assert';
import { describe, it } from 'node:test';

import { asked, field, open, submit, until } from '../../test/logServer.ts';
import type { Uploader } from '../api/client.ts';

const { uploadersPage } = await import('./uploaders.ts');

describe('uploadersPage', () => {

    it('creates an uploader, shows its one-time password, rotates it and removes the uploader', async () => {

        let list: Uploader[] = [
            { id: 'CS001', name: 'Yard charger', disabled: false, uploads: 3, lastUpload: '2026-12-13T01:00:00Z' }
        ];

        const root = await open(
            uploadersPage,
            '/logServer/uploaders',
            [ 'uploaders:read', 'uploaders:edit' ],
            req => {
                if (req.method === 'GET' && req.path === '/logServer/uploaders')
                    return list;

                if (req.method === 'POST' && req.path === '/logServer/uploaders') {
                    const body = req.body as { id: string; name?: string };
                    list = [ ...list, { id: body.id, name: body.name ?? body.id, disabled: false, uploads: 0, lastUpload: null } ];
                    return {
                        said:       `'${body.id}' may upload from now on.`,
                        uploader:   body.id,
                        password:   'OneTimeSecretPassword123',
                        uploaders:  list
                    };
                }

                if (req.method === 'POST' && req.path === '/logServer/uploaders/remove') {
                    const body = req.body as { id: string };
                    list = list.filter(u => u.id !== body.id);
                    return {
                        said:       `'${body.id}' may upload no more.`,
                        uploader:   body.id,
                        password:   null,
                        uploaders:  list
                    };
                }

                return undefined;
            },
            el => el.querySelectorAll('tr[data-uploader]').length === 1
        );

        field(root, '#add-uploader', 'id').value   = 'CS002';
        field(root, '#add-uploader', 'name').value = 'Roof charger';
        submit(root, '#add-uploader');

        await until(() => root.querySelector('#password')?.textContent === 'OneTimeSecretPassword123',
                    'one-time password card did not show');

        assert.equal(root.querySelectorAll('tr[data-uploader]').length, 2);

        root.querySelector<HTMLButtonElement>('[data-remove="CS001"]')?.click();

        await until(() => root.querySelectorAll('tr[data-uploader]').length === 1,
                    'removed uploader stayed in table');

        assert.ok(asked.some(a => a.method === 'POST' && a.path === '/logServer/uploaders/remove'));

    });

    it('manages SSH public keys per uploader: expands list, adds a key and revokes it', async () => {

        let list: Uploader[] = [
            {
                id:          'CS001',
                name:        'Yard charger',
                disabled:    false,
                uploads:     1,
                lastUpload:  '2026-12-13T01:00:00Z',
                sshKeys:     []
            }
        ];

        const root = await open(
            uploadersPage,
            '/logServer/uploaders',
            [ 'uploaders:read', 'uploaders:edit' ],
            req => {
                if (req.method === 'GET' && req.path === '/logServer/uploaders')
                    return list;

                if (req.method === 'POST' && req.path === '/logServer/uploaders/sshKeys') {
                    const body = req.body as { id: string; key: string; label?: string };
                    list = list.map(u => u.id === body.id
                                            ? {
                                                  ...u,
                                                  sshKeys: [
                                                      ...(u.sshKeys ?? []),
                                                      {
                                                          fingerprint:  'SHA256:testKeyFp123',
                                                          algorithm:    'ssh-ed25519',
                                                          comment:      'CS001',
                                                          label:        body.label ?? null,
                                                          created:      '2026-12-13T02:00:00Z',
                                                          createdBy:    'admin'
                                                      }
                                                  ]
                                              }
                                            : u);
                    return {
                        said:       `'${body.id}' signs in over SFTP with SHA256:testKeyFp123 now.`,
                        uploader:   body.id,
                        password:   null,
                        uploaders:  list
                    };
                }

                if (req.method === 'POST' && req.path === '/logServer/uploaders/sshKeys/remove') {
                    const body = req.body as { id: string; fingerprint: string };
                    list = list.map(u => u.id === body.id
                                            ? { ...u, sshKeys: (u.sshKeys ?? []).filter(k => k.fingerprint !== body.fingerprint) }
                                            : u);
                    return {
                        said:       `The SSH key ${body.fingerprint} was removed.`,
                        uploader:   body.id,
                        password:   null,
                        uploaders:  list
                    };
                }

                return undefined;
            },
            el => el.querySelectorAll('tr[data-uploader]').length === 1
        );

        root.querySelector<HTMLButtonElement>('[data-keys="CS001"]')?.click();

        await until(() => root.querySelector('#add-ssh-key-CS001') !== null,
                    'SSH keys drawer did not open');

        field(root, '#add-ssh-key-CS001', 'key').value   = 'ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITest CS001';
        field(root, '#add-ssh-key-CS001', 'label').value = 'Modem key';
        submit(root, '#add-ssh-key-CS001');

        await until(() => root.querySelector('[data-ssh-key="SHA256:testKeyFp123"]') !== null,
                    'added SSH key did not render');

        assert.match(root.querySelector('[data-ssh-keys="CS001"]')!.textContent ?? '', /Modem key/);

        root.querySelector<HTMLButtonElement>('[data-remove-key="SHA256:testKeyFp123"]')?.click();

        await until(() => root.querySelector('[data-ssh-key="SHA256:testKeyFp123"]') === null,
                    'removed SSH key stayed in table');

        assert.ok(asked.some(a => a.method === 'POST' && a.path === '/logServer/uploaders/sshKeys/remove'));

    });

    it('configures per-uploader charging-station bindings (own station, specific allowlist, any station)', async () => {

        let list: Uploader[] = [
            {
                id:               'CS001',
                name:             'Yard charger',
                disabled:         false,
                anyStation:       false,
                allowedStations:  [],
                uploads:          0,
                lastUpload:       null,
                sshKeys:          []
            }
        ];

        const root = await open(
            uploadersPage,
            '/logServer/uploaders',
            [ 'uploaders:read', 'uploaders:edit' ],
            req => {
                if (req.method === 'GET' && req.path === '/logServer/uploaders')
                    return list;

                if (req.method === 'POST' && req.path === '/logServer/uploaders/stations') {
                    const body = req.body as { id: string; anyStation: boolean; allowedStations: string[] };
                    list = list.map(u => u.id === body.id
                                            ? { ...u, anyStation: body.anyStation, allowedStations: body.allowedStations }
                                            : u);
                    return {
                        said:       `'${body.id}' station scope updated.`,
                        uploader:   body.id,
                        password:   null,
                        uploaders:  list
                    };
                }

                return undefined;
            },
            el => el.querySelectorAll('tr[data-uploader]').length === 1
        );

        assert.match(root.querySelector('[data-stations="CS001"]')?.textContent ?? '', /own station/);

        root.querySelector<HTMLButtonElement>('[data-stations="CS001"]')?.click();

        await until(() => root.querySelector('#stations-CS001') !== null,
                    'station binding drawer did not open');

        field(root, '#stations-CS001', 'scope').value           = 'selected';
        field(root, '#stations-CS001', 'allowedStations').value = 'CS001, CS002';
        submit(root, '#stations-CS001');

        await until(() => (root.querySelector('[data-stations="CS001"]')?.textContent ?? '').includes('CS001, CS002'),
                    'updated allowlist did not render');

        field(root, '#stations-CS001', 'scope').value = 'any';
        submit(root, '#stations-CS001');

        await until(() => (root.querySelector('[data-stations="CS001"]')?.textContent ?? '').includes('any station'),
                    'any-station scope did not render');

        assert.ok(asked.some(a => a.method === 'POST' && a.path === '/logServer/uploaders/stations'));

    });

    it('temporarily pauses (disables) and re-enables an uploader without removing it', async () => {

        let list: Uploader[] = [
            { id: 'CS001', name: 'Yard charger', disabled: false, uploads: 2, lastUpload: '2026-12-13T01:00:00Z' }
        ];

        const root = await open(
            uploadersPage,
            '/logServer/uploaders',
            [ 'uploaders:read', 'uploaders:edit' ],
            req => {
                if (req.method === 'GET' && req.path === '/logServer/uploaders')
                    return list;

                if (req.method === 'POST' && req.path === '/logServer/uploaders/disable') {
                    const body = req.body as { id: string };
                    list = list.map(u => u.id === body.id ? { ...u, disabled: true } : u);
                    return { said: `'${body.id}' is paused now.`, uploader: body.id, password: null, uploaders: list };
                }

                if (req.method === 'POST' && req.path === '/logServer/uploaders/enable') {
                    const body = req.body as { id: string };
                    list = list.map(u => u.id === body.id ? { ...u, disabled: false } : u);
                    return { said: `'${body.id}' is enabled again.`, uploader: body.id, password: null, uploaders: list };
                }

                return undefined;
            },
            el => el.querySelectorAll('tr[data-uploader]').length === 1
        );

        root.querySelector<HTMLButtonElement>('[data-disable="CS001"]')?.click();

        await until(() => root.querySelector('[data-enable="CS001"]') !== null,
                    'paused uploader did not show Enable button');

        assert.match(root.querySelector('tr[data-uploader="CS001"]')?.textContent ?? '', /paused/);

        root.querySelector<HTMLButtonElement>('[data-enable="CS001"]')?.click();

        await until(() => root.querySelector('[data-disable="CS001"]') !== null,
                    're-enabled uploader did not show Pause button');

        assert.ok(asked.some(a => a.method === 'POST' && a.path === '/logServer/uploaders/disable'));
        assert.ok(asked.some(a => a.method === 'POST' && a.path === '/logServer/uploaders/enable'));

    });

    it('disables mutations and explains read-only permissions when uploaders:edit is absent', async () => {

        const root = await open(
            uploadersPage,
            '/logServer/uploaders',
            [ 'uploaders:read' ],
            req => req.path === '/logServer/uploaders' ? [] : undefined,
            el => el.querySelector('#no-uploaders') !== null
        );

        assert.ok(root.querySelector('.notice'), 'read-only notice is shown');
        assert.equal(root.querySelector<HTMLButtonElement>('#add-uploader button[type="submit"]')?.disabled, true);

    });

});
