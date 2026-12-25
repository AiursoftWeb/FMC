import Uploader from './uploader.js';

function initFileUploads() {
    document.querySelectorAll('[data-file-upload]').forEach(function (container) {
        if (container.dataset.uploaderInitialized === 'true') {
            return;
        }
        container.dataset.uploaderInitialized = 'true';

        const fileInputEl = container.querySelector('input[type="file"].dropify');
        const progressEl = container.querySelector('.progress');
        const progressbarEl = container.querySelector('.progress-bar');
        const addressInputEl = container.querySelector('input:not([type="file"])');
        const locEl = container.querySelector('[data-upload-localization]');

        if (!fileInputEl || !progressEl || !progressbarEl || !addressInputEl) {
            return;
        }

        const sizeInMb = Number(container.dataset.sizeInMb || 0);
        const validExtensions = (container.dataset.validExtensions || '').split(' ').filter(Boolean);
        const uploadUrl = container.dataset.uploadUrl || '';

        const options = {};
        if (locEl) {
            options.messages = {
                'default': locEl.dataset.default || '',
                'replace': locEl.dataset.replace || '',
                'remove': locEl.dataset.remove || '',
                'error': locEl.dataset.error || ''
            };
            options.error = {
                'fileSize': locEl.dataset.fileSize || '',
                'minWidth': locEl.dataset.minWidth || '',
                'maxWidth': locEl.dataset.maxWidth || '',
                'minHeight': locEl.dataset.minHeight || '',
                'maxHeight': locEl.dataset.maxHeight || '',
                'imageFormat': locEl.dataset.imageFormat || '',
                'fileExtension': locEl.dataset.fileExtension || ''
            };
        }

        new Uploader({
            fileInput: $(fileInputEl),
            progress: $(progressEl),
            progressbar: $(progressbarEl),
            addressInput: $(addressInputEl),
            sizeInMb: sizeInMb,
            validExtensions: validExtensions,
            uploadUrl: uploadUrl
        }).init(options);
    });
}

if (document.readyState === 'complete') {
    initFileUploads();
} else {
    window.addEventListener('load', initFileUploads);
}
