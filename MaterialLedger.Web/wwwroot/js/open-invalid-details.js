// A browser cannot point at a rejected field inside a closed section, so open the section first.
document.addEventListener('invalid', event => {
    const section = event.target.closest('details');
    if (section) section.open = true;
}, true);
