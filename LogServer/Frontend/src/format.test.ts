import { strict as assert } from 'node:assert';
import { describe, it } from 'node:test';

import { durationOf, sizeOf } from './format.ts';

describe('format', () => {

    it('formats byte sizes across units', () => {
        assert.equal(sizeOf(-1),               '-');
        assert.equal(sizeOf(Number.NaN),       '-');
        assert.equal(sizeOf(0),                '0 B');
        assert.equal(sizeOf(512),              '512 B');
        assert.equal(sizeOf(1536),             '1.5 KiB');
        assert.equal(sizeOf(25 * 1024),        '25 KiB');
        assert.equal(sizeOf(2.5 * 1024 ** 2),  '2.5 MiB');
        assert.equal(sizeOf(3 * 1024 ** 3),    '3.0 GiB');
    });

    it('formats durations in seconds, minutes and hours', () => {
        assert.equal(durationOf(-5),    '-');
        assert.equal(durationOf(45),    '45 s');
        assert.equal(durationOf(1800),  '30 min');
        assert.equal(durationOf(3600),  '1 h');
        assert.equal(durationOf(5400),  '1 h 30 min');
    });

});
