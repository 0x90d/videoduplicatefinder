// Run by PlayerScriptTests, or by hand: node --test player.test.js
const test = require('node:test');
const assert = require('node:assert');
const { timeline, lookUp, catchUp, clock } = require('../../VDF.Web/wwwroot/player.js');

const side = (length, offset = 0) => ({ length, offset });
const pair = (a, b, frames = [], clip = false) => ({ a, b, clip, frames: frames.map(at => ({ at })) });

test('two copies share their seconds', () => {
    const line = timeline(pair(side(200), side(202)));
    assert.equal(line.end(), 202);
    assert.equal(line.local('a', 50), 50);
    assert.equal(line.local('b', 50), 50);
    assert.equal(line.clip(), null);
});

test('shifting B moves B only, without rounding errors', () => {
    const line = timeline(pair(side(200), side(200)));
    for (let i = 0; i < 14; i++) line.move(0.1);
    assert.equal(line.shift, 1.4);
    assert.equal(line.local('a', 50), 50);
    assert.equal(line.local('b', 50), 51.4);
    for (let i = 0; i < 14; i++) line.move(-0.1);
    assert.equal(line.shift, 0);
});

test('a clip lies where it was found', () => {
    const line = timeline(pair(side(600), side(60, 42), [], true));
    assert.equal(line.end(), 600);
    assert.equal(line.local('b', 72), 30);
    assert.ok(line.local('b', 10) < 0);
    assert.deepEqual(line.clip(), [42, 102]);
    line.move(2);
    assert.deepEqual(line.clip(), [40, 100]);
    // It does not matter which one is A.
    assert.deepEqual(timeline(pair(side(60, 42), side(600), [], true)).clip(), [42, 102]);
});

test('the bar reaches to the end of the longer file', () => {
    const line = timeline(pair(side(100), side(80, 50)));
    assert.equal(line.end(), 130);
    line.move(-5);
    assert.equal(line.end(), 135);
    assert.equal(line.clamp(999), 135);
    assert.equal(line.clamp(-1), 0);
});

test('from picture to picture', () => {
    const line = timeline(pair(side(100), side(100), [25, 50, 75]));
    assert.equal(line.next(50, 1), 2);
    assert.equal(line.next(50, -1), 0);
    assert.equal(line.next(60, -1), 1);
    assert.equal(line.next(75, 1), -1);
    assert.equal(line.next(10, -1), -1);
    assert.equal(line.frameAt(50.01), 1);
    assert.equal(line.frameAt(51), -1);
});

test('where a stream can show a place', () => {
    assert.equal(lookUp([[8, 20]], 10, 10, false), 10);
    assert.equal(lookUp([[10.04, 20]], 10, 10, false), 10.04);   // the next picture is a little later
    assert.equal(lookUp([[8, 12], [14, 20]], 13, 8, false), 14); // over a hole
    assert.equal(lookUp([], 10, 10, false), 'wait');
    assert.equal(lookUp([[8, 20]], 22, 10, false), 'wait');
    assert.equal(lookUp([[8, 20]], 40, 10, false), 'restart');   // converting all of it would take longer
    assert.equal(lookUp([[8, 20]], 5, 10, false), 'restart');
    assert.equal(lookUp([[8, 20]], 5, 10, true), 'restart');
    assert.equal(lookUp([[8, 20]], 20, 10, true), 'end');
    assert.equal(lookUp([], 10, 10, true), 'end');
});

test('the second video keeps up with the first', () => {
    // Played like the browser does, 60 times a second: from 0.2 seconds off to less than a picture within 1.5 seconds.
    for (const start of [0.2, -0.2, 0.05]) {
        let ahead = start;
        for (let i = 0; i < 60 * 1.5; i++) ahead -= catchUp(ahead) / 60;
        assert.ok(Math.abs(ahead) < 0.03, start + ' -> ' + ahead);
    }
    assert.equal(catchUp(0.01), 0);
    assert.equal(catchUp(-9), -0.16);
});

test('times', () => {
    assert.equal(clock(0), '0:00');
    assert.equal(clock(100.04, true), '1:40.0');
    assert.equal(clock(59.97, true), '1:00.0');
    assert.equal(clock(3725), '1:02:05');
});
