(function () {
    var countText = document.getElementById("bulletin-count");
    var count = parseInt(countText.getAttribute("data-count"), 10);
    var current = 0;
    var lightbox = document.getElementById("bulletin-lightbox");
    var largeImage = document.getElementById("bulletin-large-image");
    var detailText = document.getElementById("bulletin-detail-text");
    var previous = document.getElementById("bulletin-previous");
    var next = document.getElementById("bulletin-next");

    if (isNaN(count)) {
        count = 0;
    }

    function bind(element, eventName, handler) {
        if (element.addEventListener) {
            element.addEventListener(eventName, handler, false);
        } else if (element.attachEvent) {
            element.attachEvent("on" + eventName, handler);
        }
    }

    function getEvent(eventObject) {
        return eventObject || window.event;
    }

    function getTarget(eventObject) {
        return eventObject.target || eventObject.srcElement;
    }

    function stopEvent(eventObject) {
        if (eventObject.preventDefault) {
            eventObject.preventDefault();
        }
        eventObject.returnValue = false;
        return false;
    }

    function updateCounter() {
        if (count === 0) {
            countText.innerHTML = "0 / 0";
        } else {
            countText.innerHTML = (current + 1) + " / " + count;
        }
    }

    function showSlide(index) {
        if (count === 0) {
            return;
        }
        current = (index + count) % count;
        for (var i = 0; i < count; i++) {
            var slide = document.getElementById("bulletin-slide-" + i);
            slide.className = i === current
                ? "bulletin-slide bulletin-slide-active"
                : "bulletin-slide";
        }
        updateCounter();
        if (lightbox.className.indexOf("bulletin-lightbox-open") !== -1) {
            openLightbox();
        }
    }

    function openLightbox() {
        var image = document.getElementById("bulletin-open-" + current).getElementsByTagName("img")[0];
        var description = document.getElementById("bulletin-description-" + current);
        largeImage.src = image.src;
        detailText.innerHTML = description.innerHTML;
        lightbox.className = "bulletin-lightbox bulletin-lightbox-open";
    }

    function closeLightbox() {
        lightbox.className = "bulletin-lightbox";
    }

    function changeSlide(amount) {
        if (count > 0) {
            showSlide(current + amount);
        }
    }

    bind(previous, "click", function (eventObject) {
        changeSlide(-1);
        return stopEvent(getEvent(eventObject));
    });

    bind(next, "click", function (eventObject) {
        changeSlide(1);
        return stopEvent(getEvent(eventObject));
    });

    bind(document.getElementById("bulletin-close"), "click", function (eventObject) {
        closeLightbox();
        return stopEvent(getEvent(eventObject));
    });

    bind(lightbox, "click", function (eventObject) {
        var event = getEvent(eventObject);
        if (getTarget(event) === lightbox) {
            closeLightbox();
        }
    });

    for (var index = 0; index < count; index++) {
        (function (slideIndex) {
            bind(document.getElementById("bulletin-open-" + slideIndex), "click", function (eventObject) {
                showSlide(slideIndex);
                openLightbox();
                return stopEvent(getEvent(eventObject));
            });
        }(index));
    }

    bind(document, "keydown", function (eventObject) {
        var event = getEvent(eventObject);
        var target = getTarget(event);
        var tagName = target && target.tagName ? target.tagName.toLowerCase() : "";
        if (tagName === "input" || tagName === "textarea" || tagName === "select") {
            return true;
        }

        if (event.keyCode === 37) {
            changeSlide(-1);
            return stopEvent(event);
        }
        if (event.keyCode === 39) {
            changeSlide(1);
            return stopEvent(event);
        }
        if (event.keyCode === 27 && lightbox.className.indexOf("bulletin-lightbox-open") !== -1) {
            closeLightbox();
            return stopEvent(event);
        }
        return true;
    });

    previous.disabled = count < 2;
    next.disabled = count < 2;
    updateCounter();
}());
