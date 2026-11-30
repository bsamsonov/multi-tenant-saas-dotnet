// Optional enhancements. The shop works without this file.
(function () {
  'use strict';
  var sort = document.getElementById('shop-sort');
  if (sort && sort.form) {
    sort.addEventListener('change', function () { sort.form.submit(); });
  }
})();
