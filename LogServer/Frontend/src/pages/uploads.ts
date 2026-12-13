import { api,
         type ArchiveEntry,
         type PreviewMode,
         type Upload,
         type UploadFilter,
         type UploadInspection,
         type UploadPreview,
         type Uploads } from '../api/client';
import { auth } from '../auth';
import { sizeOf } from '../format';
import { logs } from '@node/logs/store';
import type { Page } from '@node/router';
import { reloadButton, shell } from '@node/shell';
import { errorMessage, formatSince, formatTimestamp } from '@node/ui';
import { html, nothing, render, repeat, type TemplateResult } from '@node/view';

interface InspectorState {
    loading:          boolean;
    error:            string;
    inspection:       UploadInspection | null;
    entryFilter:      string;
    selectedEntry:    string | null;
    previewLoading:   boolean;
    previewError:     string;
    preview:          UploadPreview | null;
    mode:             PreviewMode;
    lineFilter:       string;
}

/**
 * Every file the charging stations uploaded, with what is known of how it
 * came - filtered by uploader and by charging station, the newest or the
 * oldest first - each to inspect (archive contents and bounded head/tail log
 * viewer with live line filtering), to download, and to remove.
 *
 * The filters are no form: each choice asks the node at once, and is kept in
 * the address of the page, so that a list of one station's uploads can be
 * sent to somebody as a link. A new upload is drawn as it arrives, where the
 * node's event stream runs.
 */
export const uploadsPage: Page = {

    title: 'Uploads',

    render({ root, url }) {

        const content = shell(root, {
            active:    '/logServer/uploads',
            title:     'Uploads',
            subtitle:  'the log files the charging stations sent.',
            actions:   reloadButton(() => load())
        });

        render(content, html`<div class="loading">Loading ...</div>`);

        const mayRemove   = auth.can('uploads', 'edit');
        const pageSize    = 200;

        let cancelled     = false;
        let current: Uploads | null = null;
        let take          = pageSize;
        let opened        = new Set<number>();
        let selected      = new Set<number>();
        let inspectors    = new Map<number, InspectorState>();
        let said          = '';
        let problem       = '';

        const filter: UploadFilter = {
            uploader:         url.searchParams.get('uploader')        ?? undefined,
            chargingStation:  url.searchParams.get('chargingStation') ?? undefined,
            search:           url.searchParams.get('search')          ?? undefined,
            since:            url.searchParams.get('since')           ?? undefined,
            until:            url.searchParams.get('until')           ?? undefined,
            order:            url.searchParams.get('order') === 'oldest' ? 'oldest' : 'newest'
        };

        let searchDraft  = filter.search ?? '';
        let searchTimer: ReturnType<typeof setTimeout> | null = null;


        function stateOf(Upload: Upload): InspectorState {

            let state = inspectors.get(Upload.id);

            if (state === undefined) {
                state = {
                    loading:         false,
                    error:           '',
                    inspection:      null,
                    entryFilter:     '',
                    selectedEntry:   null,
                    previewLoading:  false,
                    previewError:    '',
                    preview:         null,
                    mode:            defaultModeFor(Upload.fileName),
                    lineFilter:      ''
                };
                inspectors.set(Upload.id, state);
            }

            return state;

        }


        function draw(): void {

            if (current === null)
                return;

            const uploads = current;

            render(content, html`

                <section class="card" id="uploads">

                    <h2><i class="fa-solid fa-file-arrow-up"></i> Uploads
                        <span class="chip" id="uploads-total">${uploads.total}</span>
                    </h2>

                    ${filtersView(uploads)}

                    ${selected.size > 0 ? bulkBarView(uploads) : nothing}

                    ${uploads.uploads.length === 0
                          ? html`<p class="hint" id="no-uploads">${hasActiveFilter()
                                    ? 'Nothing uploaded matches the filter.'
                                    : 'Nothing was uploaded yet. The Log server page says where charging stations upload to.'}</p>`
                          : html`
                              <div class="table-scroll">
                                  <table class="records uploads">
                                      <thead>
                                          <tr>
                                              <th class="upload-select">
                                                  <input type="checkbox" id="select-all-uploads"
                                                         title="Select all shown uploads"
                                                         .checked=${uploads.uploads.every(u => selected.has(u.id))}
                                                         @change=${(event: Event) => toggleSelectAll((event.target as HTMLInputElement).checked)} />
                                              </th>
                                              <th>
                                                  <button type="button" class="link sort" id="sort-time" title="Sort by time"
                                                          @click=${() => setFilter({ order: filter.order === 'oldest' ? 'newest' : 'oldest' })}>
                                                      Time <i class="fa-solid ${filter.order === 'oldest' ? 'fa-arrow-up' : 'fa-arrow-down'}"></i>
                                                  </button>
                                              </th>
                                              <th>Charging station</th>
                                              <th>File</th>
                                              <th class="right">Size</th>
                                              <th class="upload-protocol">Via</th>
                                              <th>Uploader</th>
                                              <th>From</th>
                                              <th></th>
                                          </tr>
                                      </thead>
                                      <tbody>
                                          ${repeat(uploads.uploads, upload => upload.id, upload => uploadRows(upload))}
                                      </tbody>
                                  </table>
                              </div>

                              ${uploads.uploads.length < uploads.total ? html`
                                  <div class="form-actions">
                                      <button type="button" class="btn small" id="more" @click=${() => { take += pageSize; void load(); }}>
                                          Show ${Math.min(pageSize, uploads.total - uploads.uploads.length)} more
                                      </button>
                                      <span class="muted">${uploads.uploads.length} of ${uploads.total} shown</span>
                                  </div>
                              ` : nothing}
                          `}

                    <div class="form-actions">
                        <span id="uploads-note"  class="form-notice" role="status">${said}</span>
                        <span id="uploads-error" class="form-error"  role="alert">${problem}</span>
                    </div>

                </section>

            `);

        }


        function hasActiveFilter(): boolean {
            return Boolean(filter.uploader || filter.chargingStation || filter.search || filter.since || filter.until);
        }


        function bulkBarView(Uploads: Uploads): TemplateResult {

            const chosenIds    = [...selected].sort((a, b) => a - b);
            const shownById    = new Map(Uploads.uploads.map(u => [ u.id, u.size ]));
            let knownBytes     = 0;
            for (const id of chosenIds)
                knownBytes += shownById.get(id) ?? 0;

            return html`
                <div class="bulk-bar" id="bulk-actions">
                    <span>
                        <strong id="bulk-count">${chosenIds.length}</strong> upload(s) selected
                        ${knownBytes > 0 ? html`<span class="muted">(${sizeOf(knownBytes)})</span>` : nothing}
                    </span>
                    <div class="bulk-buttons">
                        <a class="btn small primary" id="bulk-download"
                           href=${api.logServer.archiveURL(chosenIds)} download>
                            <i class="fa-solid fa-file-zipper"></i> Download .zip
                        </a>
                        ${mayRemove ? html`
                            <button type="button" class="btn small danger" id="bulk-remove"
                                    @click=${() => void removeSelected()}>Remove selected</button>
                        ` : nothing}
                        <button type="button" class="btn small" id="bulk-clear"
                                @click=${() => { selected.clear(); draw(); }}>Clear selection</button>
                    </div>
                </div>
            `;

        }


        /** Who uploaded, of which charging station, matching what, and between when: each asks at once. */
        function filtersView(Uploads: Uploads): TemplateResult {

            // What is filtered by stays offered even where the node no longer
            // knows it - an address typed by hand - so that it can be undone.
            const uploaders  = withChosen(Uploads.uploaders,        filter.uploader);
            const stations   = withChosen(Uploads.chargingStations, filter.chargingStation);

            return html`
                <div class="upload-filters">

                    <label>Search
                        <input type="search" id="filter-search"
                               placeholder="File, station, SHA-256, IP, #id ..."
                               .value=${searchDraft}
                               @input=${onSearchInput}
                               @change=${onSearchCommit} />
                    </label>

                    <label>Charging station
                        <select id="filter-station" @change=${(event: Event) => setFilter({ chargingStation: (event.target as HTMLSelectElement).value || undefined })}>
                            <option value="" ?selected=${!filter.chargingStation}>every one</option>
                            ${stations.map(name => html`<option value=${name} ?selected=${name === filter.chargingStation}>${name}</option>`)}
                        </select>
                    </label>

                    <label>Uploader
                        <select id="filter-uploader" @change=${(event: Event) => setFilter({ uploader: (event.target as HTMLSelectElement).value || undefined })}>
                            <option value="" ?selected=${!filter.uploader}>every one</option>
                            ${uploaders.map(name => html`<option value=${name} ?selected=${name === filter.uploader}>${name}</option>`)}
                        </select>
                    </label>

                    <label>Since
                        <input type="datetime-local" id="filter-since"
                               .value=${toLocalDateTimeInput(filter.since)}
                               @change=${(event: Event) => setFilter({ since: fromLocalDateTimeInput((event.target as HTMLInputElement).value) })} />
                    </label>

                    <label>Until
                        <input type="datetime-local" id="filter-until"
                               .value=${toLocalDateTimeInput(filter.until)}
                               @change=${(event: Event) => setFilter({ until: fromLocalDateTimeInput((event.target as HTMLInputElement).value) })} />
                    </label>

                    <label>Order
                        <select id="filter-order" @change=${(event: Event) => setFilter({ order: (event.target as HTMLSelectElement).value === 'oldest' ? 'oldest' : 'newest' })}>
                            <option value="newest" ?selected=${filter.order !== 'oldest'}>newest first</option>
                            <option value="oldest" ?selected=${filter.order === 'oldest'}>oldest first</option>
                        </select>
                    </label>

                    ${hasActiveFilter() ? html`
                        <button type="button" class="btn small" id="filter-clear"
                                @click=${() => setFilter({ uploader: undefined, chargingStation: undefined, search: undefined, since: undefined, until: undefined })}>Show all</button>
                    ` : nothing}

                </div>
            `;

        }


        /** One upload, and below it - where opened - its metadata, archive contents and log viewer. */
        function uploadRows(Upload: Upload): TemplateResult {

            const open = opened.has(Upload.id);

            return html`
                <tr data-upload="${Upload.id}" class="upload ${open ? 'opened' : ''}" @click=${(event: Event) => toggle(event, Upload)}>
                    <td class="upload-select" @click=${(event: Event) => event.stopPropagation()}>
                        <input type="checkbox" data-select="${Upload.id}"
                               .checked=${selected.has(Upload.id)}
                               @change=${(event: Event) => toggleSelect(Upload.id, (event.target as HTMLInputElement).checked)} />
                    </td>
                    <td class="upload-time" title="${Upload.timestamp}">
                        ${formatTimestamp(Upload.timestamp)} <span class="muted">${formatSince(Upload.timestamp)}</span>
                    </td>
                    <td class="upload-station">
                        <button type="button" class="link" title="Only the uploads of ${Upload.chargingStation}"
                                @click=${(event: Event) => { event.stopPropagation(); setFilter({ chargingStation: Upload.chargingStation }); }}>${Upload.chargingStation}</button>
                    </td>
                    <td class="upload-file">${Upload.fileName}</td>
                    <td class="right">${sizeOf(Upload.size)}</td>
                    <td class="upload-protocol"><span class="chip">${Upload.protocol}</span></td>
                    <td class="upload-uploader">
                        <button type="button" class="link" title="Only the uploads of ${Upload.uploader}"
                                @click=${(event: Event) => { event.stopPropagation(); setFilter({ uploader: Upload.uploader }); }}>${Upload.uploader}</button>
                    </td>
                    <td class="upload-from">${Upload.remoteAddress}</td>
                    <td class="upload-actions" @click=${(event: Event) => event.stopPropagation()}>
                        <button type="button" class="btn small ${open ? 'active' : ''}" data-inspect="${Upload.id}"
                                title="Inspect archive contents or read log lines"
                                @click=${() => toggleOpen(Upload)}>${open ? 'Hide' : 'Inspect'}</button>
                        <a class="btn small" href=${api.logServer.fileURL(Upload.id)} download=${Upload.fileName} title="Save it">Download</a>
                        ${mayRemove ? html`
                            <button type="button" class="btn small danger" data-remove="${Upload.id}"
                                    @click=${() => void remove(Upload)}>Remove</button>
                        ` : nothing}
                    </td>
                </tr>
                ${open ? html`
                    <tr class="upload-details" data-details="${Upload.id}">
                        <td colspan="9">
                            <div class="kv-list">
                                <div class="kv"><span class="k">Upload</span><span class="v">${Upload.id}</span></div>
                                <div class="kv"><span class="k">Kept</span><span class="v">${Upload.timestamp}</span></div>
                                <div class="kv"><span class="k">Size</span><span class="v">${Upload.size} bytes</span></div>
                                <div class="kv"><span class="k">SHA-256</span><span class="v"><code>${Upload.sha256}</code></span></div>
                                <div class="kv"><span class="k">Stored as</span><span class="v"><code>${Upload.storedAs}</code></span></div>
                                ${Upload.contentType ? html`<div class="kv"><span class="k">Content type</span><span class="v"><code>${Upload.contentType}</code></span></div>` : nothing}
                                ${Upload.userAgent   ? html`<div class="kv"><span class="k">User agent</span><span class="v"><code>${Upload.userAgent}</code></span></div>`     : nothing}
                            </div>

                            ${inspectorView(Upload)}
                        </td>
                    </tr>
                ` : nothing}
            `;

        }


        function inspectorView(Upload: Upload): TemplateResult {

            const state = stateOf(Upload);

            if (state.loading)
                return html`<div class="upload-inspector"><p class="hint">Inspecting '${Upload.fileName}' ...</p></div>`;

            if (state.error.length > 0)
                return html`<div class="upload-inspector"><p class="form-error" role="alert">${state.error}</p></div>`;

            const inspection = state.inspection;

            if (inspection === null)
                return html`<div class="upload-inspector"></div>`;

            const isArchive = inspection.kind === 'zip' || inspection.kind === 'tar.gz' || inspection.kind === 'tar';

            return html`
                <div class="upload-inspector" data-kind="${inspection.kind}">

                    ${isArchive ? archiveView(Upload, state, inspection) : nothing}

                    ${inspection.kind === 'binary'
                          ? html`<p class="hint" data-binary="${Upload.id}">Binary file (${sizeOf(Upload.size)}) - download it to open.</p>`
                          : previewView(Upload, state, isArchive)}

                </div>
            `;

        }


        function archiveView(Upload:      Upload,
                             State:       InspectorState,
                             Inspection:  UploadInspection): TemplateResult {

            const needle   = State.entryFilter.trim().toLowerCase();
            const entries  = needle.length === 0
                                 ? Inspection.entries
                                 : Inspection.entries.filter(entry => entry.path.toLowerCase().includes(needle));

            return html`
                <div class="archive-browser" data-archive="${Upload.id}">

                    <div class="archive-toolbar">
                        <strong><i class="fa-solid fa-file-zipper"></i> ${Inspection.kind.toUpperCase()} archive</strong>
                        <span class="chip">${Inspection.entries.length}${Inspection.entriesTruncated ? '+' : ''} file(s)</span>
                        ${Inspection.entries.length > 5 ? html`
                            <input type="search" class="archive-filter" data-archive-filter="${Upload.id}"
                                   placeholder="Filter files in archive ..."
                                   .value=${State.entryFilter}
                                   @input=${(event: Event) => { State.entryFilter = (event.target as HTMLInputElement).value; draw(); }} />
                        ` : nothing}
                    </div>

                    ${entries.length === 0
                          ? html`<p class="hint">${Inspection.entries.length === 0 ? 'The archive holds no files.' : 'No file in the archive matches the filter.'}</p>`
                          : html`
                              <div class="table-scroll archive-scroll">
                                  <table class="records archive-entries">
                                      <thead>
                                          <tr><th>Entry</th><th class="right">Size</th><th></th></tr>
                                      </thead>
                                      <tbody>
                                          ${repeat(entries, entry => entry.path, entry => archiveRow(Upload, State, entry))}
                                      </tbody>
                                  </table>
                              </div>
                          `}

                </div>
            `;

        }


        function archiveRow(Upload:  Upload,
                            State:   InspectorState,
                            Entry:   ArchiveEntry): TemplateResult {

            const chosen = State.selectedEntry === Entry.path;

            return html`
                <tr data-entry="${Entry.path}" class="${chosen ? 'chosen' : ''}">
                    <td class="entry-path">
                        <button type="button" class="link" @click=${() => void selectEntry(Upload, Entry.path)}>${Entry.path}</button>
                    </td>
                    <td class="right">${sizeOf(Entry.size)}</td>
                    <td class="upload-actions">
                        <button type="button" class="btn small ${chosen ? 'active' : ''}"
                                data-read-entry="${Entry.path}"
                                @click=${() => void selectEntry(Upload, Entry.path)}>Read</button>
                        <a class="btn small" href=${api.logServer.entryURL(Upload.id, Entry.path)} download title="Save this file">Download</a>
                    </td>
                </tr>
            `;

        }


        function previewView(Upload:     Upload,
                             State:      InspectorState,
                             IsArchive:  boolean): TemplateResult {

            if (IsArchive && State.selectedEntry === null && !State.previewLoading)
                return html`<p class="hint">Choose a file in the archive above to read it here.</p>`;

            if (State.previewLoading)
                return html`<p class="hint">Loading preview ...</p>`;

            if (State.previewError.length > 0)
                return html`<p class="form-error" role="alert">${State.previewError}</p>`;

            const preview = State.preview;

            if (preview === null)
                return html``;

            if (preview.binary)
                return html`<p class="hint" data-binary-entry="${preview.name}">'${preview.name}' is a binary file (${sizeOf(preview.totalSize)}) - download it to open.</p>`;

            const rawText    = preview.text ?? '';
            const allLines   = rawText.length === 0 ? [] : rawText.replace(/\r\n/g, '\n').split('\n');
            const needle     = State.lineFilter.trim().toLowerCase();
            const matching   = needle.length === 0
                                   ? allLines
                                   : allLines.filter(line => line.toLowerCase().includes(needle));

            const rawURL     = IsArchive && State.selectedEntry !== null
                                   ? api.logServer.entryURL(Upload.id, State.selectedEntry, true)
                                   : api.logServer.fileURL(Upload.id, true);

            return html`
                <div class="preview-panel" data-preview="${Upload.id}">

                    <div class="preview-toolbar">
                        <code class="preview-name">${preview.name}</code>

                        ${preview.truncated ? html`
                            <span class="muted">
                                (${preview.mode === 'tail' ? 'last' : 'first'} ${sizeOf(preview.shownBytes)} of ${sizeOf(preview.totalSize)})
                            </span>
                            <div class="preview-modes">
                                <button type="button" class="btn small ${State.mode === 'head' ? 'active' : ''}"
                                        data-mode="head"
                                        @click=${() => void switchMode(Upload, 'head')}>Beginning</button>
                                <button type="button" class="btn small ${State.mode === 'tail' ? 'active' : ''}"
                                        data-mode="tail"
                                        @click=${() => void switchMode(Upload, 'tail')}>End (tail)</button>
                            </div>
                        ` : html`
                            <span class="muted">(${sizeOf(preview.totalSize)})</span>
                        `}

                        <input type="search" class="line-filter" data-line-filter="${Upload.id}"
                               placeholder="Filter lines ..."
                               .value=${State.lineFilter}
                               @input=${(event: Event) => { State.lineFilter = (event.target as HTMLInputElement).value; draw(); }} />

                        ${needle.length > 0 ? html`
                            <span class="muted" data-line-matches="${Upload.id}">${matching.length} of ${allLines.length} line(s)</span>
                        ` : nothing}

                        <a class="btn small" href=${rawURL} target="_blank" rel="noopener" title="Open raw text in a new tab">Raw</a>
                    </div>

                    ${rawText.length === 0
                          ? html`<p class="hint">The file is empty.</p>`
                          : matching.length === 0
                                ? html`<p class="hint">No line in this view matches '${State.lineFilter}'.</p>`
                                : html`<pre class="log-preview" data-log-text="${Upload.id}">${matching.join('\n')}</pre>`}

                </div>
            `;

        }


        function toggle(Event: Event, Upload: Upload): void {

            // A click that selects text is somebody copying, not opening.
            if ((window.getSelection()?.toString() ?? '').length > 0 || (Event.target as HTMLElement).closest('a, button, input, select') !== null)
                return;

            toggleOpen(Upload);

        }


        function toggleOpen(Upload: Upload): void {

            if (opened.has(Upload.id)) {
                opened.delete(Upload.id);
                draw();
                return;
            }

            opened.add(Upload.id);
            draw();

            const state = stateOf(Upload);

            if (state.inspection === null && !state.loading)
                void inspect(Upload);

        }


        async function inspect(Upload: Upload): Promise<void> {

            const state    = stateOf(Upload);
            state.loading  = true;
            state.error    = '';
            draw();

            try
            {

                const inspection = await api.logServer.inspectUpload(Upload.id);

                if (cancelled)
                    return;

                state.inspection  = inspection;
                state.loading     = false;

                if (inspection.kind === 'text' || inspection.kind === 'gzip') {
                    await loadPreview(Upload, null, state.mode);
                    return;
                }

                if ((inspection.kind === 'zip' || inspection.kind === 'tar.gz' || inspection.kind === 'tar') &&
                    inspection.entries.length > 0)
                {
                    const preferred = preferredArchiveEntry(inspection.entries);
                    if (preferred !== null) {
                        await selectEntry(Upload, preferred.path);
                        return;
                    }
                }

                draw();

            }
            catch (error)
            {
                if (!cancelled) {
                    state.loading  = false;
                    state.error    = `Could not inspect '${Upload.fileName}': ${errorMessage(error)}`;
                    draw();
                }
            }

        }


        async function selectEntry(Upload: Upload, EntryPath: string): Promise<void> {

            const state          = stateOf(Upload);
            state.selectedEntry  = EntryPath;
            state.mode           = defaultModeFor(EntryPath);

            await loadPreview(Upload, EntryPath, state.mode);

        }


        async function switchMode(Upload: Upload, Mode: PreviewMode): Promise<void> {

            const state = stateOf(Upload);

            if (state.mode === Mode && state.preview !== null)
                return;

            state.mode = Mode;

            await loadPreview(Upload, state.selectedEntry, Mode);

        }


        async function loadPreview(Upload:     Upload,
                                   EntryPath:  string | null,
                                   Mode:       PreviewMode): Promise<void> {

            const state           = stateOf(Upload);
            state.previewLoading  = true;
            state.previewError    = '';
            draw();

            try
            {

                const preview = await api.logServer.previewUpload(Upload.id, {
                                    entry:  EntryPath ?? undefined,
                                    mode:   Mode
                                });

                if (cancelled)
                    return;

                state.preview         = preview;
                state.previewLoading  = false;
                draw();

            }
            catch (error)
            {
                if (!cancelled) {
                    state.previewLoading  = false;
                    state.previewError    = `Could not load preview: ${errorMessage(error)}`;
                    draw();
                }
            }

        }


        function onSearchInput(Event: Event): void {

            searchDraft = (Event.target as HTMLInputElement).value;

            if (searchTimer !== null)
                clearTimeout(searchTimer);

            searchTimer = setTimeout(() => {
                searchTimer = null;
                const next = searchDraft.trim() || undefined;
                if (filter.search !== next)
                    setFilter({ search: next });
            }, 200);

        }


        function onSearchCommit(Event: Event): void {

            searchDraft = (Event.target as HTMLInputElement).value;

            if (searchTimer !== null) {
                clearTimeout(searchTimer);
                searchTimer = null;
            }

            const next = searchDraft.trim() || undefined;

            if (filter.search !== next)
                setFilter({ search: next });

        }


        function toggleSelect(Id: number, Checked: boolean): void {
            if (Checked)
                selected.add(Id);
            else
                selected.delete(Id);
            draw();
        }


        function toggleSelectAll(Checked: boolean): void {

            if (current === null)
                return;

            for (const upload of current.uploads) {
                if (Checked)
                    selected.add(upload.id);
                else
                    selected.delete(upload.id);
            }

            draw();

        }


        /** A filter changed: in the address of the page - replaced, not pushed - and asked of the node at once. */
        function setFilter(Change: Partial<UploadFilter>): void {

            Object.assign(filter, Change);

            searchDraft  = filter.search ?? '';
            take         = pageSize;
            opened       = new Set();

            const query = new URLSearchParams();

            if (filter.chargingStation)    query.set('chargingStation', filter.chargingStation);
            if (filter.uploader)           query.set('uploader',        filter.uploader);
            if (filter.search)             query.set('search',          filter.search);
            if (filter.since)              query.set('since',           filter.since);
            if (filter.until)              query.set('until',           filter.until);
            if (filter.order === 'oldest') query.set('order',           'oldest');

            const search = query.toString();

            history.replaceState(history.state, '', `${location.pathname}${search.length > 0 ? `?${search}` : ''}`);

            void load();

        }


        async function removeSelected(): Promise<void> {

            const ids = [...selected].sort((a, b) => a - b);

            if (ids.length === 0)
                return;

            if (!confirm(`Remove ${ids.length} selected upload(s) and their files? They cannot be had back.`))
                return;

            said     = '';
            problem  = '';

            try
            {
                const result = await api.logServer.removeUploads({ ids });
                said = result.said;
                for (const id of ids) {
                    selected.delete(id);
                    opened.delete(id);
                    inspectors.delete(id);
                }
                await load(false);
            }
            catch (error)
            {
                problem = errorMessage(error);
                draw();
            }

        }


        async function remove(Upload: Upload): Promise<void> {

            if (!confirm(`Remove upload ${Upload.id} - '${Upload.fileName}' of ${Upload.chargingStation} - and its file? It cannot be had back.`))
                return;

            said     = '';
            problem  = '';

            try
            {
                said = (await api.logServer.removeUpload(Upload.id)).said;
                selected.delete(Upload.id);
                opened.delete(Upload.id);
                inspectors.delete(Upload.id);
                await load(false);
            }
            catch (error)
            {
                problem = errorMessage(error);
                draw();
            }

        }


        async function load(ClearSaid = true): Promise<void> {

            if (ClearSaid) {
                said     = '';
                problem  = '';
            }

            try
            {

                const loaded = await api.logServer.uploads({ ...filter, take });

                if (cancelled)
                    return;

                current = loaded;
                draw();

            }
            catch (error)
            {
                if (!cancelled)
                    render(content, html`
                        <div class="error-box">The uploads could not be loaded: ${errorMessage(error)}</div>
                    `);
            }

        }


        // A new upload, or one removed elsewhere: asked anew - once, however
        // many arrive at a time.
        let again: ReturnType<typeof setTimeout> | null = null;

        function soon(): void {
            if (again === null)
                again = setTimeout(() => { again = null; if (!cancelled) void load(false); }, 300);
        }

        const stopUploads  = logs.onEvent<Upload>('upload',               soon);
        const stopRemoved  = logs.onEvent<{ id: number }>('uploadRemoved', soon);

        void load();

        return () => {
            cancelled = true;
            stopUploads();
            stopRemoved();
            if (again !== null)
                clearTimeout(again);
            if (searchTimer !== null)
                clearTimeout(searchTimer);
        };

    }

};


function toLocalDateTimeInput(Iso: string | undefined): string {

    if (!Iso)
        return '';

    const date = new Date(Iso);

    if (Number.isNaN(date.getTime()))
        return '';

    const pad = (n: number) => String(n).padStart(2, '0');

    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;

}

function fromLocalDateTimeInput(Value: string): string | undefined {

    const trimmed = Value.trim();

    if (trimmed.length === 0)
        return undefined;

    const date = new Date(trimmed);

    return Number.isNaN(date.getTime()) ? undefined : date.toISOString();

}


/** The names offered, with the one chosen among them where it is not. */
function withChosen(Names: string[], Chosen: string | undefined): string[] {
    return Chosen && !Names.includes(Chosen) ? [ Chosen, ...Names ] : Names;
}

/** Log files open at their newest lines ("tail") by default; structured files at their top. */
function defaultModeFor(Name: string): PreviewMode {
    const lower = Name.toLowerCase();
    return lower.endsWith('.log') || lower.endsWith('.log.gz') || lower.includes('.log.') ? 'tail' : 'head';
}

/** In a diagnostics archive, pick the first likely log/text entry to preview right away when there is only one or a clear .log file. */
function preferredArchiveEntry(Entries: ArchiveEntry[]): ArchiveEntry | null {
    if (Entries.length === 1)
        return Entries[0]!;
    return Entries.find(e => /\.(log|txt)$/i.test(e.path)) ?? null;
}
