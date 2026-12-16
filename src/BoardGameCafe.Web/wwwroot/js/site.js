const navToggle = document.querySelector("[data-nav-toggle]");
const siteNav = document.querySelector("#site-nav");
const siteHeader = document.querySelector(".site-header");

const closeNav = () => {
    if (!navToggle || !siteNav) {
        return;
    }

    siteNav.classList.remove("is-open");
    navToggle.setAttribute("aria-expanded", "false");
};

if (navToggle && siteNav) {
    navToggle.addEventListener("click", () => {
        const isOpen = siteNav.classList.toggle("is-open");
        navToggle.setAttribute("aria-expanded", String(isOpen));
    });

    siteNav.addEventListener("click", (event) => {
        if (event.target.closest("a, button") && window.matchMedia("(max-width: 860px)").matches) {
            closeNav();
        }
    });

    document.addEventListener("keydown", (event) => {
        if (event.key === "Escape") {
            closeNav();
        }
    });
}

if (siteHeader) {
    let lastScrollY = Math.max(window.scrollY, 0);
    let ticking = false;

    const updateHeader = () => {
        ticking = false;
        const currentY = Math.max(window.scrollY, 0);
        const delta = currentY - lastScrollY;

        if (currentY <= 120) {
            siteHeader.classList.remove("is-hidden");
        } else if (delta > 6) {
            siteHeader.classList.add("is-hidden");
            closeNav();
        } else if (delta < -6) {
            siteHeader.classList.remove("is-hidden");
        }

        lastScrollY = currentY;
    };

    window.addEventListener("scroll", () => {
        if (!ticking) {
            ticking = true;
            window.requestAnimationFrame(updateHeader);
        }
    }, { passive: true });
}
